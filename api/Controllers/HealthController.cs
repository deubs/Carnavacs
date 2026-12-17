using System.Data.Common;
using System.Diagnostics;
using Carnavacs.Api.Controllers.Helpers;
using Carnavacs.Api.Domain;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure;
using Carnavacs.Api.Infrastructure.Services;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Carnavacs.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class HealthController : ControllerBase
    {
        private static readonly DateTime _startTime = DateTime.UtcNow;
        private readonly DapperContext _dbContext;
        private readonly ILogger<HealthController> _logger;
        private readonly TicketekSyncState _ticketek;
        private readonly IConfiguration _configuration;

        public HealthController(DapperContext dbContext, ILogger<HealthController> logger,
            TicketekSyncState ticketek, IConfiguration configuration)
        {
            _dbContext = dbContext;
            _logger = logger;
            _ticketek = ticketek;
            _configuration = configuration;
        }

        /// <summary>Liveness probe: the process answers. Never touches the database.</summary>
        [HttpGet("live")]
        [AllowAnonymous]
        [EndpointName("HealthLive")]
        public IActionResult Live() => Ok(new { status = "alive" });

        /// <summary>
        /// Readiness probe: 200 only when SQL Server answers, so a load balancer stops sending
        /// turnstiles to a replica that cannot validate.
        /// </summary>
        [HttpGet("ready")]
        [AllowAnonymous]
        [EndpointName("HealthReady")]
        public async Task<IActionResult> Ready()
        {
            var database = await CheckDatabaseAsync();
            if (!database.Connected)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { status = "database unreachable" });
            if (!database.SchemaReady)
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new { status = "database schema not migrated (scripts/Migrations)" });
            return Ok(new { status = "ready" });
        }

        /// <summary>
        /// Anonymous callers get the status only (enough for a load balancer or a ping).
        /// Callers with a valid API key also get system and database metrics.
        /// </summary>
        [HttpGet]
        [AllowAnonymous]
        [EndpointName("Health")]
        [EndpointSummary("Health check with system metrics")]
        public async Task<ApiResponse<HealthReport>> Get()
        {
            var database = await CheckDatabaseAsync();
            var report = new HealthReport
            {
                Status = (database.Connected && database.SchemaReady) ? "healthy" : "degraded",
                Timestamp = DateTime.UtcNow.ToString("o"),
            };

            var auth = await HttpContext.AuthenticateAsync(ApiKeyDefaults.Scheme);
            if (auth.Succeeded)
            {
                report.UptimeSeconds = (long)(DateTime.UtcNow - _startTime).TotalSeconds;
                report.System = await GetSystemInfoAsync();
                report.Database = database;
                report.Ticketek = await GetTicketekSyncInfoAsync(database);
            }

            return new ApiResponse<HealthReport>
            {
                Success = true,
                Result = report
            };
        }

        private static async Task<SystemInfo> GetSystemInfoAsync()
        {
            var process = Process.GetCurrentProcess();

            // CPU: sample over ~100ms
            var startCpu = process.TotalProcessorTime;
            var startTime = DateTime.UtcNow;
            await Task.Delay(100);
            process.Refresh();
            var endCpu = process.TotalProcessorTime;
            var endTime = DateTime.UtcNow;
            var cpuPercent = (endCpu - startCpu).TotalMilliseconds /
                            (endTime - startTime).TotalMilliseconds /
                            Environment.ProcessorCount * 100;

            // Memory
            var memUsedMb = process.WorkingSet64 / (1024 * 1024);
            var gcInfo = GC.GetGCMemoryInfo();
            var totalMemMb = gcInfo.TotalAvailableMemoryBytes / (1024 * 1024);
            var memPercent = totalMemMb > 0 ? (double)memUsedMb / totalMemMb * 100 : 0;

            // Disk
            var appPath = AppContext.BaseDirectory;
            var driveRoot = Path.GetPathRoot(appPath) ?? "/";
            var drive = new DriveInfo(driveRoot);
            var diskPercent = 100.0 - ((double)drive.AvailableFreeSpace / drive.TotalSize * 100);
            var diskFreeMb = drive.AvailableFreeSpace / (1024 * 1024);

            return new SystemInfo
            {
                CpuPercent = Math.Round(cpuPercent, 1),
                MemoryPercent = Math.Round(memPercent, 1),
                MemoryUsedMb = memUsedMb,
                MemoryTotalMb = totalMemMb,
                DiskPercent = Math.Round(diskPercent, 1),
                DiskFreeMb = diskFreeMb,
                MachineName = Environment.MachineName
            };
        }

        private async Task<TicketekSyncInfo> GetTicketekSyncInfoAsync(DatabaseInfo database)
        {
            bool enabled = _configuration.GetValue<bool>("TicketApi:Sync");
            var info = new TicketekSyncInfo
            {
                Enabled = enabled,
                ShowName = _ticketek.ShowName,
                LastSuccessUtc = _ticketek.LastSuccessUtc,
                LastAttemptUtc = _ticketek.LastAttemptUtc,
                LastTicketCount = _ticketek.LastTicketCount,
                LastError = _ticketek.LastError,
            };

            if (!enabled || !database.Connected || !database.SchemaReady)
                return info;

            try
            {
                var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(_dbContext.ConnectionString) { ConnectTimeout = 3 };
                await using var conn = new Microsoft.Data.SqlClient.SqlConnection(cs.ConnectionString);
                await conn.OpenAsync();
                var row = await conn.QueryFirstOrDefaultAsync<TicketekSyncInfo>(new CommandDefinition(@"
                    SELECT TOP 1
                        Showname AS ShowName,
                        LastSuccessUtc,
                        LastAttemptUtc,
                        LastTicketCount,
                        LastError
                    FROM dbo.TicketekSyncWatermarks
                    ORDER BY LastAttemptUtc DESC", commandTimeout: 3));
                if (row != null)
                {
                    row.Enabled = enabled;
                    return row;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not read cluster-wide Ticketek sync status");
            }
            return info;
        }

        private async Task<DatabaseInfo> CheckDatabaseAsync()
        {
            var sw = Stopwatch.StartNew();
            try
            {
                // Short connect timeout of its own: a probe must answer within the kubelet's timeout.
                var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(_dbContext.ConnectionString) { ConnectTimeout = 3 };
                await using var conn = new Microsoft.Data.SqlClient.SqlConnection(cs.ConnectionString);
                await conn.OpenAsync();
                // Columns and tables added by scripts/Migrations/2027-01-ticketek-validation.sql.
                // Without them every validation or sync would fail: keep the replica out of the VIP and say why.
                int schema = await conn.QuerySingleAsync<int>(new CommandDefinition(@"
                    SELECT CASE WHEN COL_LENGTH('dbo.TicketekTickets', 'UsedRequestId') IS NULL
                                  OR COL_LENGTH('dbo.QREntradasLecturas', 'RequestId') IS NULL
                                  OR OBJECT_ID('dbo.TicketekSyncWatermarks', 'U') IS NULL
                                THEN 0 ELSE 1 END", commandTimeout: 3));
                sw.Stop();
                if (schema == 0)
                    _logger.LogError("Database schema is missing the 2027 migration (scripts/Migrations/2027-01-ticketek-validation.sql)");
                return new DatabaseInfo { Connected = true, SchemaReady = schema == 1, ResponseTimeMs = (int)sw.ElapsedMilliseconds };
            }
            catch (Exception ex)
            {
                sw.Stop();
                _logger.LogWarning(ex, "Database health check failed");
                return new DatabaseInfo { Connected = false, ResponseTimeMs = (int)sw.ElapsedMilliseconds };
            }
        }
    }
}
