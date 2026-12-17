using System.Data;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Domain.Helpers;
using Carnavacs.Api.Infrastructure.Interfaces;
using Dapper;
using Microsoft.Data.SqlClient;
using TicketekTicket = Carnavacs.Api.Domain.Entities.Ticketek.Ticket;

namespace Carnavacs.Api.Infrastructure.Services
{
    /// <summary>What the last sync did, for /api/Health.</summary>
    public class TicketekSyncState
    {
        private readonly object _gate = new();
        public DateTime? LastSuccessUtc { get; private set; }
        public DateTime? LastAttemptUtc { get; private set; }
        public string? LastError { get; private set; }
        public int LastTicketCount { get; private set; }
        public string? ShowName { get; private set; }

        public void Success(string show, int count)
        {
            lock (_gate)
            {
                LastAttemptUtc = LastSuccessUtc = DateTime.UtcNow;
                ShowName = show;
                LastTicketCount = count;
                LastError = null;
            }
        }

        public void Failure(string error)
        {
            lock (_gate)
            {
                LastAttemptUtc = DateTime.UtcNow;
                LastError = error;
            }
        }
    }

    /// <summary>
    /// Copies tonight's Ticketek tickets into TicketekTickets every TicketApi:IntervalSeconds.
    /// Validation reads that table only, so turnstiles keep working while Ticketek or the
    /// internet link is down (with the tickets synced so far).
    ///
    /// Several API replicas may run this service: an exclusive application lock in SQL Server
    /// lets one of them sync at a time; the others skip the round.
    /// </summary>
    public class TicketekSyncService : BackgroundService
    {
        public const string LockResource = "carnaval-ticketek-sync";

        /// <summary>Re-read a little before the last stored change: the API filter is per minute.</summary>
        public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(2);

        /// <summary>No show has been synced yet: ask for everything.</summary>
        public static readonly DateTime Beginning = new(2000, 1, 1);

        private const int MaxPagesPerRound = 2000;

        private readonly ILogger<TicketekSyncService> _logger;
        private readonly IConfiguration _configuration;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly TicketekSyncState _state;
        private readonly DapperContext _db;

        public TicketekSyncService(ILogger<TicketekSyncService> logger, IConfiguration configuration,
            IServiceScopeFactory scopeFactory, TicketekSyncState state, DapperContext db)
        {
            _db = db;
            _logger = logger;
            _configuration = configuration;
            _scopeFactory = scopeFactory;
            _state = state;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_configuration.GetValue<bool>("TicketApi:Sync"))
            {
                _logger.LogInformation("Ticketek sync disabled (TicketApi:Sync=false)");
                return;
            }

            int intervalSeconds = Math.Max(1, _configuration.GetValue<int?>("TicketApi:IntervalSeconds") ?? 5);
            int consecutiveFailures = 0;
            _logger.LogInformation("Ticketek sync every {Seconds} s", intervalSeconds);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await SyncOnceAsync(stoppingToken);
                    consecutiveFailures = 0;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    _state.Failure(ex.GetType().Name);
                    _logger.LogError(ex, "Ticketek sync failed (consecutive failures: {Count})", consecutiveFailures);
                }

                int delaySeconds = consecutiveFailures == 0
                    ? intervalSeconds
                    : Math.Min(60, intervalSeconds * (1 << Math.Min(consecutiveFailures - 1, 4)));

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        public async Task SyncOnceAsync(CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var client = scope.ServiceProvider.GetRequiredService<TicketekClient>();

            Event? evt = await unitOfWork.Events.GetCurrentAsync();
            if (evt == null || string.IsNullOrWhiteSpace(evt.ShowName))
            {
                _logger.LogDebug("Ticketek sync skipped: no current event with a ShowName");
                return;
            }
            string showName = evt.ShowName.Truncate(200)!;
            unitOfWork.Commit(); // release the read transaction before the HTTP calls

            await using var connection = new SqlConnection(_db.ConnectionString);
            await connection.OpenAsync(ct);

            if (!await TryLockAsync(connection, ct))
            {
                _logger.LogDebug("Ticketek sync skipped: another replica holds the lock");
                return;
            }

            int pages = 0, total = 0;
            bool completed = false;
            DateTime? maxUpdatedAt = null;
            try
            {
                DateTime? watermark = await GetWatermarkAsync(connection, showName, ct);
                DateTime since = watermark is DateTime last ? last - Overlap : Beginning;
                maxUpdatedAt = watermark;

                string? nextId = null;
                while (pages < MaxPagesPerRound)
                {
                    var page = await client.GetPageAsync(showName, since, nextId, ct);
                    if (page == null || page.Tickets.Count == 0)
                    {
                        completed = true;
                        break;
                    }

                    foreach (var t in page.Tickets)
                    {
                        var updated = SqlDate(t.UpdatedAt);
                        if (updated.HasValue && (!maxUpdatedAt.HasValue || updated.Value > maxUpdatedAt.Value))
                            maxUpdatedAt = updated.Value;
                    }

                    await UpsertAsync(connection, page.Tickets, ct);
                    pages++;
                    total += page.Tickets.Count;

                    // Stop when the API says there is nothing left, or would hand out the same page again.
                    if (page.RemainingTickets <= 0 || string.IsNullOrEmpty(page.LastId) || page.LastId == nextId)
                    {
                        completed = true;
                        break;
                    }
                    nextId = page.LastId;
                }

                if (completed)
                {
                    await SaveWatermarkSuccessAsync(connection, showName, maxUpdatedAt, total, ct);
                    _state.Success(showName, total);
                    if (total > 0)
                        _logger.LogDebug("Ticketek sync: {Tickets} tickets in {Pages} pages for {Show}", total, pages, showName);
                }
                else
                {
                    const string err = "MaxPagesPerRound reached; watermark not advanced";
                    _logger.LogWarning("Ticketek sync hit MaxPagesPerRound ({Max}) for {Show} ({Tickets} tickets); watermark not advanced",
                        MaxPagesPerRound, showName, total);
                    await SaveWatermarkFailureAsync(connection, showName, err, ct);
                    _state.Failure(err);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                await TrySaveWatermarkFailureAsync(connection, showName, ex.GetType().Name);
                throw;
            }
            finally
            {
                // Closing a pooled connection keeps its session (and a session lock) alive in the
                // pool: release explicitly. A crashed pod drops the TCP session, which also releases it.
                await ReleaseLockAsync(connection, _logger);
            }
        }

        /// <summary>Session lock, so it spans the per-page transactions. Release with <see cref="ReleaseLockAsync"/>.</summary>
        internal static async Task<bool> TryLockAsync(SqlConnection connection, CancellationToken ct = default)
        {
            const string sql = @"DECLARE @r int;
                                 EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                                                         @LockOwner = 'Session', @LockTimeout = 0;
                                 SELECT @r;";
            int r = await connection.ExecuteScalarAsync<int>(
                new CommandDefinition(sql, new { resource = LockResource }, cancellationToken: ct));
            return r >= 0;
        }

        /// <summary>A date missing from the JSON (null or DateTime.MinValue) does not fit a SQL datetime: store NULL.</summary>
        private static DateTime? SqlDate(DateTime? value) => value is DateTime dt && dt.Year >= 1753 ? dt : null;

        internal static async Task ReleaseLockAsync(SqlConnection connection, ILogger? logger = null)
        {
            if (connection.State != ConnectionState.Open)
                return;
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "EXEC sp_releaseapplock @Resource = @resource, @LockOwner = 'Session'",
                    new { resource = LockResource },
                    commandTimeout: 5));
            }
            catch (Exception ex)
            {
                // Never mask the original exception, and never return a connection with a leaked
                // session applock back to the pool.
                logger?.LogWarning(ex, "Failed to release Ticketek sync applock; clearing SQL pool");
                try { SqlConnection.ClearPool(connection); } catch { }
            }
        }

        private static async Task<DateTime?> GetWatermarkAsync(SqlConnection connection, string showName, CancellationToken ct)
        {
            const string sql = "SELECT LastCompletedAt FROM TicketekSyncWatermarks WHERE Showname = @showName";
            return await connection.ExecuteScalarAsync<DateTime?>(
                new CommandDefinition(sql, new { showName }, cancellationToken: ct));
        }

        private static async Task SaveWatermarkSuccessAsync(SqlConnection connection, string showName, DateTime? lastCompletedAt, int count, CancellationToken ct)
        {
            const string sql = @"
                UPDATE TicketekSyncWatermarks
                SET LastCompletedAt = @lastCompletedAt,
                    LastSuccessUtc = @nowUtc,
                    LastAttemptUtc = @nowUtc,
                    LastTicketCount = @count,
                    LastError = NULL
                WHERE Showname = @showName;
                IF @@ROWCOUNT = 0
                    INSERT INTO TicketekSyncWatermarks (Showname, LastCompletedAt, LastSuccessUtc, LastAttemptUtc, LastTicketCount, LastError)
                    VALUES (@showName, @lastCompletedAt, @nowUtc, @nowUtc, @count, NULL);";
            await connection.ExecuteAsync(new CommandDefinition(
                sql,
                new { showName, lastCompletedAt, nowUtc = DateTime.UtcNow, count },
                cancellationToken: ct));
        }

        private static async Task SaveWatermarkFailureAsync(SqlConnection connection, string showName, string error, CancellationToken ct)
        {
            const string sql = @"
                UPDATE TicketekSyncWatermarks
                SET LastAttemptUtc = @nowUtc,
                    LastError = @error
                WHERE Showname = @showName;
                IF @@ROWCOUNT = 0
                    INSERT INTO TicketekSyncWatermarks (Showname, LastCompletedAt, LastSuccessUtc, LastAttemptUtc, LastTicketCount, LastError)
                    VALUES (@showName, NULL, NULL, @nowUtc, 0, @error);";
            await connection.ExecuteAsync(new CommandDefinition(
                sql,
                new { showName, nowUtc = DateTime.UtcNow, error = error.Truncate(200) },
                cancellationToken: ct));
        }

        private async Task TrySaveWatermarkFailureAsync(SqlConnection connection, string showName, string error)
        {
            if (connection.State != ConnectionState.Open)
                return;
            try
            {
                await SaveWatermarkFailureAsync(connection, showName, error, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not persist Ticketek sync failure to TicketekSyncWatermarks");
            }
        }

        private const int UpsertBatchSize = 50;

        /// <summary>
        /// Insert new tickets and update changed ones in small transactions without SERIALIZABLE
        /// range locks (sp_getapplock already guarantees a single sync writer). Never touches
        /// UsedAt/UsedDevice/UsedRequestId: a resync cannot "un-burn" a ticket.
        /// </summary>
        public static async Task UpsertAsync(IDbConnection connection, IReadOnlyCollection<TicketekTicket> tickets, CancellationToken ct = default)
        {
            const string sql = @"
                UPDATE TicketekTickets
                SET Event = @Event, Sequence = @Sequence, Barcode = @Barcode,
                    Dlvy_type = @Dlvy_type, Mjt = @Mjt, Price_type = @Price_type,
                    Row = @Row, Seat = @Seat, Section = @Section, Showname = @Showname,
                    Status = @Status, UpdatedAt = @UpdatedAt
                WHERE Id = @Id
                  AND (UpdatedAt IS NULL OR (@UpdatedAt IS NOT NULL AND UpdatedAt <= @UpdatedAt));

                IF @@ROWCOUNT = 0 AND NOT EXISTS (SELECT 1 FROM TicketekTickets WHERE Id = @Id)
                    INSERT INTO TicketekTickets (Id, Event, Sequence, Barcode, CreatedAt, Dlvy_type, Mjt,
                            Price_type, Row, Seat, Section, Showname, Status, UpdatedAt)
                    VALUES (@Id, @Event, @Sequence, @Barcode, @CreatedAt, @Dlvy_type, @Mjt,
                            @Price_type, @Row, @Seat, @Section, @Showname, @Status, @UpdatedAt);";

            var rows = tickets.Where(t => !string.IsNullOrEmpty(t._id) && t.Barcode > 0).Select(t => new
            {
                Id = t._id.Truncate(64)!,
                Event = t.Event.Truncate(100),
                t.Sequence,
                t.Barcode,
                CreatedAt = SqlDate(t.CreatedAt),
                Dlvy_type = t.Dlvy_type.Truncate(50),
                t.Mjt,
                Price_type = t.Price_type.Truncate(100),
                Row = t.Row.Truncate(20),
                t.Seat,
                Section = t.Section.Truncate(100),
                Showname = t.Showname.Truncate(200),
                t.Status,
                UpdatedAt = SqlDate(t.UpdatedAt)
            }).ToList();
            if (rows.Count == 0)
                return;

            if (connection.State != ConnectionState.Open)
                connection.Open();

            for (int i = 0; i < rows.Count; i += UpsertBatchSize)
            {
                ct.ThrowIfCancellationRequested();
                var batch = rows.GetRange(i, Math.Min(UpsertBatchSize, rows.Count - i));
                using var tx = connection.BeginTransaction();
                await connection.ExecuteAsync(new CommandDefinition(sql, batch, tx, cancellationToken: ct));
                tx.Commit();
            }
        }
    }
}
