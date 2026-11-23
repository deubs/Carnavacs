using System.Text;

namespace Carnavacs.Api.Infrastructure
{
    /// <summary>
    /// Checks required configuration once at startup so a bad deployment fails immediately
    /// with a message that names the missing setting.
    /// </summary>
    public static class StartupConfig
    {
        public const int MinJwtKeyBytes = 32;

        public static void Validate(IConfiguration config)
        {
            var errors = new List<string>();

            if (string.IsNullOrWhiteSpace(config.GetConnectionString("Carnaval")))
                errors.Add("ConnectionStrings:Carnaval is missing");

            var jwtKey = config["Jwt:Key"];
            if (string.IsNullOrWhiteSpace(jwtKey) || Encoding.UTF8.GetByteCount(jwtKey) < MinJwtKeyBytes)
                errors.Add($"Jwt:Key is missing or shorter than {MinJwtKeyBytes} bytes");

            if (string.IsNullOrWhiteSpace(config["Jwt:Issuer"]))
                errors.Add("Jwt:Issuer is missing");

            if (!IsHex(config["Membership:ValidationKey"]))
                errors.Add("Membership:ValidationKey is missing or is not a hex string");

            var servers = config.GetSection("QuentroApi:Servers").Get<string[]>();
            if (servers == null || servers.Length == 0)
                errors.Add("QuentroApi:Servers must list at least one Quentro box URL");

            if (errors.Count > 0)
                throw new InvalidOperationException(
                    "Invalid configuration (see appsettings.json.sample): " + string.Join("; ", errors));
        }

        public static bool IsHex(string? value)
        {
            if (string.IsNullOrEmpty(value) || value.Length % 2 != 0)
                return false;
            return value.All(Uri.IsHexDigit);
        }
    }
}
