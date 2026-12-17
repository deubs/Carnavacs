using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;

namespace Carnavacs.Api.Controllers.Helpers
{
    public static class ApiKeyDefaults
    {
        public const string Scheme = "ApiKey";
        public const string HeaderName = "X-API-Key";
        public const string ConfigSection = "ApiKeys";
        public const string Role = "ApiClient";
        public const int MinKeyLength = 32;
    }

    public static class ApiKeyAuthenticationExtensions
    {
        public static AuthenticationBuilder AddApiKeyAuthentication(this AuthenticationBuilder builder)
        {
            return builder.AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                ApiKeyDefaults.Scheme, options => { });
        }
    }

    public class ApiKeyAuthenticationOptions : AuthenticationSchemeOptions
    {
    }

    /// <summary>
    /// Holds the configured API keys. Configuration section "ApiKeys" maps a client name to its key:
    /// "ApiKeys": { "dashboard": "...", "tango01": "...", "tango02": "..." }.
    /// Keys shorter than <see cref="ApiKeyDefaults.MinKeyLength"/> are ignored, so sample
    /// placeholders never authenticate anyone.
    /// </summary>
    public class ApiKeyStore
    {
        private readonly List<(string Client, byte[] Hash)> _keys = new();

        public ApiKeyStore(IConfiguration configuration, ILogger<ApiKeyStore> logger)
        {
            foreach (var entry in configuration.GetSection(ApiKeyDefaults.ConfigSection).GetChildren())
            {
                var key = entry.Value;
                if (string.IsNullOrWhiteSpace(key) || key.Length < ApiKeyDefaults.MinKeyLength)
                {
                    logger.LogWarning("API key for client {Client} ignored: shorter than {Min} characters",
                        entry.Key, ApiKeyDefaults.MinKeyLength);
                    continue;
                }
                _keys.Add((entry.Key, Hash(key)));
            }

            if (_keys.Count == 0)
                logger.LogError("No usable API keys configured in section {Section}: every device call will be rejected",
                    ApiKeyDefaults.ConfigSection);
        }

        public int Count => _keys.Count;

        /// <summary>Returns the client name that owns the key, or null.</summary>
        public string? FindClient(string providedKey)
        {
            var provided = Hash(providedKey);
            string? match = null;
            // No early exit: every configured key is compared in constant time.
            foreach (var (client, hash) in _keys)
            {
                if (CryptographicOperations.FixedTimeEquals(provided, hash))
                    match = client;
            }
            return match;
        }

        private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
    }

    public class ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeyAuthenticationOptions>
    {
        private readonly ApiKeyStore _store;

        public ApiKeyAuthenticationHandler(
            IOptionsMonitor<ApiKeyAuthenticationOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            ApiKeyStore store)
            : base(options, logger, encoder)
        {
            _store = store;
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(ApiKeyDefaults.HeaderName, out var values))
                return Task.FromResult(AuthenticateResult.NoResult());

            var providedApiKey = values.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(providedApiKey))
                return Task.FromResult(AuthenticateResult.NoResult());

            var client = _store.FindClient(providedApiKey);
            if (client == null)
                return Task.FromResult(AuthenticateResult.Fail("Invalid API Key"));

            var claims = new[] {
                new Claim(ClaimTypes.Name, client),
                new Claim(ClaimTypes.Role, ApiKeyDefaults.Role)
            };

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
