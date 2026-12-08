using System.Data;
using Carnavacs.Api.Domain.Entities;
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
            _logger.LogInformation("Ticketek sync every {Seconds} s", intervalSeconds);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await SyncOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _state.Failure(ex.GetType().Name);
                    _logger.LogError(ex, "Ticketek sync failed");
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), stoppingToken);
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
            DateTime since = await unitOfWork.Tickets.GetLastSyncAsync(evt.ShowName) is DateTime last
                ? last - Overlap
                : Beginning;
            unitOfWork.Commit(); // release the read transaction before the HTTP calls

            await using var connection = new SqlConnection(_db.ConnectionString);
            await connection.OpenAsync(ct);

            if (!await TryLockAsync(connection))
            {
                _logger.LogDebug("Ticketek sync skipped: another replica holds the lock");
                return;
            }

            int pages = 0, total = 0;
            try
            {
                string? nextId = null;
                while (pages < MaxPagesPerRound)
                {
                    var page = await client.GetPageAsync(evt.ShowName, since, nextId, ct);
                    if (page == null || page.Tickets.Count == 0)
                        break;

                    await UpsertAsync(connection, page.Tickets);
                    pages++;
                    total += page.Tickets.Count;

                    // Stop when the API says there is nothing left, or would hand out the same page again.
                    if (page.RemainingTickets <= 0 || string.IsNullOrEmpty(page.LastId) || page.LastId == nextId)
                        break;
                    nextId = page.LastId;
                }
            }
            finally
            {
                // Closing a pooled connection keeps its session (and a session lock) alive in the
                // pool: release explicitly. A crashed pod drops the TCP session, which also releases it.
                await ReleaseLockAsync(connection);
            }

            _state.Success(evt.ShowName, total);
            if (total > 0)
                _logger.LogDebug("Ticketek sync: {Tickets} tickets in {Pages} pages for {Show}", total, pages, evt.ShowName);
        }

        /// <summary>Session lock, so it spans the per-page transactions. Release with <see cref="ReleaseLockAsync"/>.</summary>
        internal static async Task<bool> TryLockAsync(SqlConnection connection)
        {
            const string sql = @"DECLARE @r int;
                                 EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                                                         @LockOwner = 'Session', @LockTimeout = 0;
                                 SELECT @r;";
            int r = await connection.ExecuteScalarAsync<int>(sql, new { resource = LockResource });
            return r >= 0;
        }

        /// <summary>A date missing from the JSON (DateTime.MinValue) does not fit a SQL datetime: store NULL.</summary>
        private static DateTime? SqlDate(DateTime value) => value.Year < 1753 ? null : value;

        internal static async Task ReleaseLockAsync(SqlConnection connection)
        {
            if (connection.State == ConnectionState.Open)
                await connection.ExecuteAsync("EXEC sp_releaseapplock @Resource = @resource, @LockOwner = 'Session'",
                    new { resource = LockResource });
        }

        /// <summary>
        /// Insert new tickets and update changed ones, one transaction per page. Never touches
        /// UsedAt/UsedDevice: a resync cannot "un-burn" a ticket.
        /// </summary>
        public static async Task UpsertAsync(IDbConnection connection, IReadOnlyCollection<TicketekTicket> tickets)
        {
            const string sql = @"
                MERGE INTO TicketekTickets WITH (HOLDLOCK) AS target
                USING (SELECT @Id AS Id) AS source
                ON target.Id = source.Id
                WHEN NOT MATCHED THEN
                    INSERT (Id, Event, Sequence, Barcode, CreatedAt, Dlvy_type, Mjt,
                            Price_type, Row, Seat, Section, Showname, Status, UpdatedAt)
                    VALUES (@Id, @Event, @Sequence, @Barcode, @CreatedAt, @Dlvy_type, @Mjt,
                            @Price_type, @Row, @Seat, @Section, @Showname, @Status, @UpdatedAt)
                WHEN MATCHED AND target.UpdatedAt < @UpdatedAt THEN
                    UPDATE SET Event = @Event, Sequence = @Sequence, Barcode = @Barcode,
                               Dlvy_type = @Dlvy_type, Mjt = @Mjt, Price_type = @Price_type,
                               Row = @Row, Seat = @Seat, Section = @Section, Showname = @Showname,
                               Status = @Status, UpdatedAt = @UpdatedAt;";

            var rows = tickets.Where(t => !string.IsNullOrEmpty(t._id) && t.Barcode > 0).Select(t => new
            {
                Id = t._id,
                t.Event,
                t.Sequence,
                t.Barcode,
                CreatedAt = SqlDate(t.CreatedAt),
                t.Dlvy_type,
                t.Mjt,
                t.Price_type,
                t.Row,
                t.Seat,
                t.Section,
                t.Showname,
                t.Status,
                UpdatedAt = SqlDate(t.UpdatedAt)
            }).ToList();
            if (rows.Count == 0)
                return;

            if (connection.State != ConnectionState.Open)
                connection.Open();
            using var tx = connection.BeginTransaction();
            await connection.ExecuteAsync(sql, rows, tx);
            tx.Commit();
        }
    }
}
