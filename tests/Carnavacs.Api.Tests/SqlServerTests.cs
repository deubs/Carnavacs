using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure;
using Carnavacs.Api.Infrastructure.Services;
using Dapper;
using Microsoft.Data.SqlClient;
using TicketekTicket = Carnavacs.Api.Domain.Entities.Ticketek.Ticket;

namespace Carnavacs.Api.Tests;

/// <summary>
/// Runs only when CARNAVAL_TEST_SQL holds a connection string to a disposable SQL Server
/// (it creates and drops its own database). See docs/TESTING.md.
/// </summary>
public sealed class SqlFactAttribute : FactAttribute
{
    public SqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlServerFixture.EnvVar)))
            Skip = $"set {SqlServerFixture.EnvVar} to run against SQL Server";
    }
}

public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string EnvVar = "CARNAVAL_TEST_SQL";
    public const string Show = "CARNAVAL 2027 NOCHE 1";
    public string ConnectionString { get; private set; } = "";
    private string? _master;
    private string _database = "";

    public int CompatibilityLevel { get; private set; } = 110;

    public async Task InitializeAsync()
    {
        _master = Environment.GetEnvironmentVariable(EnvVar);
        if (string.IsNullOrWhiteSpace(_master))
            return;

        _database = "carnaval_test_" + Guid.NewGuid().ToString("N")[..12];
        if (!int.TryParse(Environment.GetEnvironmentVariable("CARNAVAL_TEST_SQL_COMPAT") ?? "110", out int level)
            || level is < 110 or > 170)
            throw new InvalidOperationException("CARNAVAL_TEST_SQL_COMPAT must be a compatibility level (110-170)");
        CompatibilityLevel = level;
        await using (var master = new SqlConnection(_master))
            // Production is SQL Server 2012 (instance SQL2012): compatibility level 110 makes newer
            // T-SQL fail here as it would there. CARNAVAL_TEST_SQL_COMPAT=160 checks the planned
            // move to SQL Server 2022. Collation as in production.
            await master.ExecuteAsync($"CREATE DATABASE [{_database}] COLLATE SQL_Latin1_General_CP1_CI_AS; ALTER DATABASE [{_database}] SET COMPATIBILITY_LEVEL = {CompatibilityLevel};");

        ConnectionString = new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;
        string dir = Path.Combine(AppContext.BaseDirectory, "Sql");
        await RunScriptAsync(Path.Combine(dir, "fixture-schema.sql"));
        // The real schema scripts of the login tables (scripts/Schema), as exported from production.
        foreach (var table in new[] { "Roles", "Usuarios", "Usuarios_Roles" })
            await RunScriptAsync(Path.Combine(dir, "Schema", table + ".sql"));
        await RunScriptAsync(Path.Combine(dir, "Migrations", "2027-01-ticketek-validation.sql"));
    }

    /// <summary>Runs a script batch by batch (GO lines), skipping USE so it stays in the test database.</summary>
    public async Task RunScriptAsync(string path)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        var batches = System.Text.RegularExpressions.Regex.Split(await File.ReadAllTextAsync(path), @"^\s*GO\s*$",
            System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var batch in batches)
        {
            if (string.IsNullOrWhiteSpace(batch) || batch.TrimStart().StartsWith("USE ", StringComparison.OrdinalIgnoreCase))
                continue;
            await conn.ExecuteAsync(batch, commandTimeout: 60);
        }
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrWhiteSpace(_master) || _database.Length == 0)
            return;
        SqlConnection.ClearAllPools();
        await using var master = new SqlConnection(_master);
        await master.ExecuteAsync($"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]");
    }
}

public class SqlServerTests : IClassFixture<SqlServerFixture>
{
    private readonly SqlServerFixture _db;

    /// <summary>Show of the event created by <see cref="TonightAsync"/>: unique per test.</summary>
    private string _show = SqlServerFixture.Show;

    public SqlServerTests(SqlServerFixture db) => _db = db;

    private SqlConnection Open()
    {
        var c = new SqlConnection(_db.ConnectionString);
        c.Open();
        return c;
    }

    /// <summary>A fresh enabled event that is "tonight" plus one sale. Returns (eventId, ventaId).</summary>
    private async Task<(int Event, int Venta)> TonightAsync()
    {
        using var c = Open();
        // Only one current event: disable earlier ones from other tests.
        await c.ExecuteAsync("UPDATE Eventos SET Habilitado = 0");
        _show = $"{SqlServerFixture.Show} {Guid.NewGuid():N}";
        int esp = await c.QuerySingleAsync<int>("INSERT Espectaculos (Nombre, Habilitado) OUTPUT INSERTED.Id VALUES ('2027', 1)");
        int ev = await c.QuerySingleAsync<int>(@"INSERT Eventos (Fecha, FechaFin, Nombre, Habilitado, EspectaculoFk, ShowName)
                                                 OUTPUT INSERTED.Id VALUES (@f, @ff, 'Noche 1', 1, @esp, @show)",
            new { f = DateTime.Today, ff = DateTime.Today.AddDays(1).AddHours(6), esp, show = _show });
        int venta = await c.QuerySingleAsync<int>("INSERT Ventas (Nombre, EventoFk) OUTPUT INSERTED.Id VALUES ('Invitacion Reina', @ev)", new { ev });
        return (ev, venta);
    }

    private static string NewBarcode() => Random.Shared.NextInt64(100_000_000_000, 999_999_999_999).ToString();

    private async Task AddTicketekAsync(string barcode, string? show = null, int status = 1)
    {
        show ??= _show;
        using var c = Open();
        await TicketekSyncService.UpsertAsync(c, new[]
        {
            new TicketekTicket { _id = Guid.NewGuid().ToString("N"), Barcode = long.Parse(barcode), Showname = show,
                                 Status = status, Section = "PLATEA AF3", UpdatedAt = DateTime.UtcNow }
        });
    }

    /// <summary>What TicketController.ValidateOnceAsync does, on a real unit of work.</summary>
    private async Task<TicketValidationResult> ScanAsync(string code, string device = "192.168.40.201", string? requestId = null)
    {
        using var uow = new UnitOfWork(new DapperContext(_db.ConnectionString));
        var result = await uow.Tickets.ValidateAsync(code, readOnly: false, deviceId: device, requestId: requestId);
        if (result.Persist)
        {
            if (result.IsExternal)
                await uow.Tickets.LogExternalAsync(code, device, result.TicketStatus, result.TicketType, requestId);
            else if (!await uow.Tickets.UseAsync(code, device, result))
                result.TicketStatus = TicketStatus.Used;
            uow.Commit();
        }
        return result;
    }

    [SqlFact]
    public async Task Ticketek_ticket_is_granted_once_and_the_read_is_logged()
    {
        await TonightAsync();
        string code = NewBarcode();
        await AddTicketekAsync(code);

        var first = await ScanAsync(code);
        var second = await ScanAsync(code, "192.168.40.202");

        Assert.True(first.IsValid);
        Assert.Equal(TicketSource.Ticketek, first.Source);
        Assert.Equal(TicketStatus.Used, second.TicketStatus);
        Assert.StartsWith("USADA-", second.M2);
        Assert.Equal("192.168.40.201", second.Gate);

        using var c = Open();
        var logs = (await c.QueryAsync<(int Estado, string Type)>(
            "SELECT EstadoQrFk, TicketType FROM QREntradasLecturas WHERE QuentroCode = @code ORDER BY Id", new { code })).ToList();
        Assert.Equal(new[] { (5, "PLATEA A"), (6, "PLATEA A") }, logs); // entered, then a retry
    }

    [SqlFact]
    public async Task Concurrent_scans_of_one_ticketek_ticket_admit_exactly_one_person()
    {
        await TonightAsync();
        string code = NewBarcode();
        await AddTicketekAsync(code);

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => ScanAsync(code, $"10.0.0.{i}"))));

        Assert.Equal(1, results.Count(r => r.IsValid));
    }

    [SqlFact]
    public async Task Concurrent_scans_of_one_legacy_ticket_admit_exactly_one_person()
    {
        var (_, venta) = await TonightAsync();
        string code = "1001" + Random.Shared.NextInt64(1_000_000_000_000_000, 9_999_999_999_999_999);
        using (var c = Open())
            await c.ExecuteAsync("INSERT AccesosEntradasQR (VentaFk, QRCodigo, EstadoQrFk) VALUES (@venta, @code, 2)", new { venta, code });

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => ScanAsync(code, $"10.0.1.{i}"))));

        Assert.Equal(1, results.Count(r => r.IsValid));
        using var check = Open();
        Assert.Equal(5, await check.QuerySingleAsync<int>("SELECT EstadoQrFk FROM AccesosEntradasQR WHERE QRCodigo = @code", new { code }));
        Assert.Equal(1, await check.QuerySingleAsync<int>(
            "SELECT COUNT(*) FROM QREntradasLecturas l JOIN AccesosEntradasQR q ON q.Id = l.QrEntradaFk WHERE q.QRCodigo = @code AND l.EstadoQrFk = 5", new { code }));
    }

    [SqlFact]
    public async Task Legacy_tables_are_checked_before_ticketek()
    {
        var (_, venta) = await TonightAsync();
        string code = NewBarcode();
        await AddTicketekAsync(code);
        using (var c = Open())
            await c.ExecuteAsync("INSERT AccesosEntradasQR (VentaFk, QRCodigo, EstadoQrFk) VALUES (@venta, @code, 2)", new { venta, code });

        var result = await ScanAsync(code);

        Assert.True(result.IsValid);
        Assert.Equal(TicketSource.Legacy, result.Source);
        using var check = Open();
        Assert.Null(await check.QuerySingleAsync<DateTime?>("SELECT UsedAt FROM TicketekTickets WHERE Barcode = @b", new { b = long.Parse(code) }));
    }

    [SqlFact]
    public async Task Ticketek_ticket_of_another_night_or_voided_is_refused_and_not_burned()
    {
        await TonightAsync();
        string otherNight = NewBarcode(), voided = NewBarcode();
        await AddTicketekAsync(otherNight, show: "CARNAVAL 2027 NOCHE 2");
        await AddTicketekAsync(voided, status: 2);

        var a = await ScanAsync(otherNight);
        var b = await ScanAsync(voided);

        Assert.Equal("OTRA NOCHE", a.M2);
        Assert.Equal("ANULADA", b.M2);
        using var c = Open();
        Assert.Equal(0, await c.QuerySingleAsync<int>(
            "SELECT COUNT(*) FROM TicketekTickets WHERE Barcode IN (@x, @y) AND UsedAt IS NOT NULL",
            new { x = long.Parse(otherNight), y = long.Parse(voided) }));
    }

    [SqlFact]
    public async Task Read_only_validation_burns_nothing()
    {
        await TonightAsync();
        string code = NewBarcode();
        await AddTicketekAsync(code);

        using (var uow = new UnitOfWork(new DapperContext(_db.ConnectionString)))
            Assert.True((await uow.Tickets.ValidateAsync(code, readOnly: true, deviceId: "x")).IsValid);

        Assert.True((await ScanAsync(code)).IsValid);
    }

    [SqlFact]
    public async Task Unknown_code_is_not_found()
    {
        await TonightAsync();
        Assert.False((await ScanAsync("999999999999")).Exists);
        Assert.False((await ScanAsync("not-a-number")).Exists);
    }

    [SqlFact]
    public async Task Resync_updates_changed_tickets_but_never_unburns_them()
    {
        await TonightAsync();
        string code = NewBarcode();
        string id = Guid.NewGuid().ToString("N");
        var t0 = new DateTime(2027, 1, 10, 3, 0, 0);
        using (var c = Open())
            await TicketekSyncService.UpsertAsync(c, new[] { new TicketekTicket { _id = id, Barcode = long.Parse(code), Showname = _show, Status = 1, Section = "POPULAR", UpdatedAt = t0 } });

        Assert.True((await ScanAsync(code)).IsValid);

        using (var c = Open())
        {
            // Newer version from Ticketek (seat change): applied, burn kept.
            await TicketekSyncService.UpsertAsync(c, new[] { new TicketekTicket { _id = id, Barcode = long.Parse(code), Showname = _show, Status = 1, Section = "PLATEA B", UpdatedAt = t0.AddMinutes(5) } });
            // Older version arriving late: ignored.
            await TicketekSyncService.UpsertAsync(c, new[] { new TicketekTicket { _id = id, Barcode = long.Parse(code), Showname = _show, Status = 1, Section = "VIEJO", UpdatedAt = t0 } });

            var row = await c.QuerySingleAsync<(string Section, DateTime? UsedAt)>("SELECT Section, UsedAt FROM TicketekTickets WHERE Id = @id", new { id });
            Assert.Equal("PLATEA B", row.Section);
            Assert.NotNull(row.UsedAt);
        }

        using var uow = new UnitOfWork(new DapperContext(_db.ConnectionString));
        Assert.True(await uow.Tickets.GetLastSyncAsync(_show) >= t0.AddMinutes(5));
        Assert.Null(await uow.Tickets.GetLastSyncAsync("SHOW THAT DOES NOT EXIST"));
    }

    [SqlFact]
    public async Task Only_one_replica_holds_the_sync_lock()
    {
        await using var a = new SqlConnection(_db.ConnectionString);
        await using var b = new SqlConnection(_db.ConnectionString);
        await a.OpenAsync();
        await b.OpenAsync();

        Assert.True(await TicketekSyncService.TryLockAsync(a));
        Assert.False(await TicketekSyncService.TryLockAsync(b));

        await TicketekSyncService.ReleaseLockAsync(a); // end of a's round
        Assert.True(await TicketekSyncService.TryLockAsync(b));
        await TicketekSyncService.ReleaseLockAsync(b);

        // A pooled connection reused after Close must not still own the lock.
        await a.CloseAsync();
        await using var c = new SqlConnection(_db.ConnectionString);
        await c.OpenAsync();
        Assert.True(await TicketekSyncService.TryLockAsync(c));
        await TicketekSyncService.ReleaseLockAsync(c);
    }

    [SqlFact]
    public async Task Stats_count_ticketek_sales_and_entries_once()
    {
        var (_, venta) = await TonightAsync();
        string a = NewBarcode(), b = NewBarcode(), legacy = "1001" + Random.Shared.NextInt64(1_000_000_000_000_000, 9_999_999_999_999_999);
        await AddTicketekAsync(a);
        await AddTicketekAsync(b);
        using (var c = Open())
            await c.ExecuteAsync("INSERT AccesosEntradasQR (VentaFk, QRCodigo, EstadoQrFk) VALUES (@venta, @legacy, 2)", new { venta, legacy });

        // Reads are counted by time window, and every test's event is "today": compare to a baseline.
        EventStats before;
        using (var uow0 = new UnitOfWork(new DapperContext(_db.ConnectionString)))
            before = await uow0.Events.GetStatsAsync(null);

        Assert.True((await ScanAsync(a)).IsValid);
        Assert.False((await ScanAsync(a)).IsValid); // retry: logged with status 6, not counted as entry
        Assert.True((await ScanAsync(legacy)).IsValid);

        using var uow = new UnitOfWork(new DapperContext(_db.ConnectionString));
        var stats = await uow.Events.GetStatsAsync(null);
        Assert.Equal(2, stats.TicketekSold);
        Assert.Equal(1, stats.TicketekUsed);
        Assert.Equal(1, stats.TicketekRemaining);
        Assert.Equal(1, stats.ExternalUsed - before.ExternalUsed);
        Assert.Equal(1, stats.CollaboratorUsed - before.CollaboratorUsed);

        var sectors = await uow.Events.GetBySectorAsync(null);
        var platea = Assert.Single(sectors);           // the Ticketek read is not also counted as a Quentro read
        Assert.Equal("PLATEA A", platea.Name);
        Assert.Equal("2", platea.Total);
        Assert.Equal("1", platea.Readed);
    }

    [SqlFact]
    public async Task Login_queries_run_on_the_real_user_schema()
    {
        using (var c = Open())
        {
            await c.ExecuteAsync("SET IDENTITY_INSERT Roles ON; INSERT Roles (Id, Nombre) VALUES (77, 'Operador'); SET IDENTITY_INSERT Roles OFF;");
            int id = await c.QuerySingleAsync<int>(@"INSERT Usuarios (Username, Email, Password, IsApproved, IsLockedOut, FirstName, LastName)
                                                     OUTPUT INSERTED.Id VALUES ('op1', 'op1@example.com', 'x', 1, 0, 'Ana', NULL)");
            await c.ExecuteAsync("INSERT Usuarios_Roles (UserFk, RoleFk) VALUES (@id, 77)", new { id });
        }

        using var uow = new UnitOfWork(new DapperContext(_db.ConnectionString));
        var user = await uow.Users.GetByUsernameAsync("op1");
        Assert.NotNull(user);
        Assert.Equal("Ana", user!.Name);
        Assert.Equal(new[] { "Operador" }, await uow.Users.GetRolesByUserIdAsync(user.Id));

        var now = new DateTime(2027, 2, 1, 22, 0, 0);
        await uow.Users.RegisterFailedLoginAsync(user.Id, now, TimeSpan.FromMinutes(10));
        await uow.Users.RegisterFailedLoginAsync(user.Id, now.AddMinutes(1), TimeSpan.FromMinutes(10));
        await uow.Users.RegisterFailedLoginAsync(user.Id, now.AddMinutes(30), TimeSpan.FromMinutes(10)); // window expired
        uow.Commit();
        user = await uow.Users.GetByUsernameAsync("op1");
        Assert.Equal(1, user!.FailedPasswordAttemptCount);
        Assert.Equal(now.AddMinutes(30), user.FailedPasswordAttemptWindowStart);

        await uow.Users.RegisterSuccessfulLoginAsync(user.Id, now.AddMinutes(31));
        uow.Commit();
        Assert.Equal(0, (await uow.Users.GetByUsernameAsync("op1"))!.FailedPasswordAttemptCount);
    }

    [SqlFact]
    public async Task Retry_of_a_granted_scan_is_granted_again_on_any_replica_without_a_second_entry()
    {
        var (_, venta) = await TonightAsync();
        string ticketek = NewBarcode(), legacy = "1001" + Random.Shared.NextInt64(1_000_000_000_000_000, 9_999_999_999_999_999);
        await AddTicketekAsync(ticketek);
        using (var c = Open())
            await c.ExecuteAsync("INSERT AccesosEntradasQR (VentaFk, QRCodigo, EstadoQrFk) VALUES (@venta, @legacy, 2)", new { venta, legacy });

        foreach (var code in new[] { ticketek, legacy })
        {
            // Each ScanAsync is a fresh unit of work: no in-memory cache in between, as on another replica.
            Assert.True((await ScanAsync(code, requestId: "scan-A")).IsValid);
            var retry = await ScanAsync(code, requestId: "scan-A");
            Assert.True(retry.IsValid);
            Assert.True(retry.IsReplay);
            Assert.False((await ScanAsync(code, requestId: "scan-B")).IsValid); // a new scan is a second entry
            Assert.False((await ScanAsync(code)).IsValid);                      // so is one without an id
        }

        using var check = Open();
        Assert.Equal(1, await check.QuerySingleAsync<int>(
            "SELECT COUNT(*) FROM QREntradasLecturas WHERE QuentroCode = @ticketek AND EstadoQrFk = 5", new { ticketek }));
        Assert.Equal(1, await check.QuerySingleAsync<int>(
            "SELECT COUNT(*) FROM QREntradasLecturas l JOIN AccesosEntradasQR q ON q.Id = l.QrEntradaFk WHERE q.QRCodigo = @legacy AND l.EstadoQrFk = 5", new { legacy }));
    }

    [SqlFact]
    public async Task A_refused_scan_retried_stays_refused()
    {
        await TonightAsync();
        string code = NewBarcode();
        await AddTicketekAsync(code);
        Assert.True((await ScanAsync(code, requestId: "first")).IsValid);
        Assert.False((await ScanAsync(code, requestId: "second")).IsValid);
        Assert.False((await ScanAsync(code, requestId: "second")).IsValid);
    }

    [SqlFact]
    public async Task Test_database_has_the_configured_compatibility_and_collation()
    {
        using var c = Open();
        Assert.Equal(_db.CompatibilityLevel, await c.QuerySingleAsync<int>("SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME()"));
        Assert.Equal("SQL_Latin1_General_CP1_CI_AS", await c.QuerySingleAsync<string>("SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))"));
    }

    [SqlFact]
    public async Task Migration_can_run_twice()
    {
        await _db.RunScriptAsync(Path.Combine(AppContext.BaseDirectory, "Sql", "Migrations", "2027-01-ticketek-validation.sql"));
    }

    [SqlFact]
    public async Task No_current_event_admits_nobody()
    {
        using (var c = Open())
            await c.ExecuteAsync("UPDATE Eventos SET Habilitado = 0");
        var result = await ScanAsync(NewBarcode());
        Assert.Equal("SIN EVENTO", result.M1);
        Assert.False(result.IsValid);
    }
}
