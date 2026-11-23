using System.Data.Common;
using System.Diagnostics;
using Carnavacs.Api.Controllers.Helpers;
using Carnavacs.Api.Domain;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure;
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

        public HealthController(DapperContext dbContext, ILogger<HealthController> logger)
        {
            _dbContext = dbContext;
            _logger = logger;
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
                Status = database.Connected ? "healthy" : "degraded",
                Timestamp = DateTime.UtcNow.ToString("o"),
            };

            var auth = await HttpContext.AuthenticateAsync(ApiKeyDefaults.Scheme);
            if (auth.Succeeded)
            {
                report.UptimeSeconds = (long)(DateTime.UtcNow - _startTime).TotalSeconds;
                report.System = await GetSystemInfoAsync();
                report.Database = database;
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

        private async Task<DatabaseInfo> CheckDatabaseAsync()
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var conn = _dbContext.CreateConnection();
                if (conn is DbConnection dbConn)
                    await dbConn.OpenAsync();
                else
                    conn.Open();
                await conn.QuerySingleAsync<int>("SELECT 1");
                sw.Stop();
                return new DatabaseInfo { Connected = true, ResponseTimeMs = (int)sw.ElapsedMilliseconds };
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
