namespace Carnavacs.Api.Domain.Entities
{
    public class HealthReport
    {
        public string Status { get; set; } = "unknown";
        public long UptimeSeconds { get; set; }
        public string Timestamp { get; set; } = string.Empty;
        public SystemInfo? System { get; set; }
        public DatabaseInfo? Database { get; set; }
        public TicketekSyncInfo? Ticketek { get; set; }
    }

    public class TicketekSyncInfo
    {
        public bool Enabled { get; set; }
        public string? ShowName { get; set; }
        public DateTime? LastSuccessUtc { get; set; }
        public DateTime? LastAttemptUtc { get; set; }
        public int LastTicketCount { get; set; }
        public string? LastError { get; set; }
    }

    public class SystemInfo
    {
        public double CpuPercent { get; set; }
        public double MemoryPercent { get; set; }
        public long MemoryUsedMb { get; set; }
        public long MemoryTotalMb { get; set; }
        public double DiskPercent { get; set; }
        public long DiskFreeMb { get; set; }
        public string MachineName { get; set; } = string.Empty;
    }

    public class DatabaseInfo
    {
        public bool Connected { get; set; }
        public bool SchemaReady { get; set; }
        public int ResponseTimeMs { get; set; }
    }
}
