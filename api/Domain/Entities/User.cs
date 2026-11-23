using System.Text.Json.Serialization;

namespace Carnavacs.Api.Domain.Entities
{
    public class User
    {
        public int Id { get; internal set; }
        public string UserName { get; internal set; } = string.Empty;
        public string Name { get; internal set; } = string.Empty;
        public string Email { get; internal set; } = string.Empty;
        [JsonIgnore]
        public string? Password { get; internal set; }
        public IEnumerable<string> Roles { get; internal set; } = [];

        // Account state from the legacy membership columns. Never serialized.
        [JsonIgnore]
        public bool? IsApproved { get; internal set; }
        [JsonIgnore]
        public bool? IsLockedOut { get; internal set; }
        [JsonIgnore]
        public bool? IsDelete { get; internal set; }
        [JsonIgnore]
        public int? FailedPasswordAttemptCount { get; internal set; }
        [JsonIgnore]
        public DateTime? FailedPasswordAttemptWindowStart { get; internal set; }

        /// <summary>Approved, not locked by an administrator and not deleted.</summary>
        [JsonIgnore]
        public bool IsActive => IsApproved == true && IsLockedOut != true && IsDelete != true;
    }
}
