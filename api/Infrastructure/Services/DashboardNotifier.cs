using Carnavacs.Api.Domain.Entities;
using System.Net.Http.Json;

namespace Carnavacs.Api.Infrastructure.Services
{
    /// <summary>
    /// Pushes ticket validation events to the monitoring dashboard (POST /api/ticket-event).
    /// Best effort: a failure here never affects the validation answer.
    /// </summary>
    public class DashboardNotifier
    {
        public const string HttpClientName = "Dashboard";
        public const string EventKeyHeader = "X-Event-Key";

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<DashboardNotifier> _logger;
        private readonly string? _url;
        private readonly string? _eventKey;
        private int _failures;

        public DashboardNotifier(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<DashboardNotifier> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _url = (configuration["Dashboard:Url"] ?? Environment.GetEnvironmentVariable("DASHBOARD_URL"))?.TrimEnd('/');
            _eventKey = configuration["Dashboard:EventKey"];

            if (string.IsNullOrWhiteSpace(_url))
                _logger.LogWarning("Dashboard:Url is not configured: ticket events will not reach the dashboard");
        }

        public async Task NotifyAsync(string code, string? deviceIp, TicketValidationResult result)
        {
            if (string.IsNullOrWhiteSpace(_url))
                return;

            try
            {
                var status = result.TicketStatus.Name switch
                {
                    "OK" or "Emmited" => "success",
                    "Used" => "already_used",
                    _ => "invalid"
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, $"{_url}/api/ticket-event")
                {
                    Content = JsonContent.Create(new
                    {
                        code,
                        device = deviceIp,
                        deviceName = deviceIp, // the dashboard maps the IP to a device name
                        gateName = result.Gate ?? "",
                        status,
                        message = result.M1 ?? result.TicketStatus.Name,
                        timestamp = DateTime.UtcNow.ToString("o")
                    })
                };
                if (!string.IsNullOrEmpty(_eventKey))
                    request.Headers.Add(EventKeyHeader, _eventKey);

                var client = _httpClientFactory.CreateClient(HttpClientName);
                using var response = await client.SendAsync(request);
                if (response.IsSuccessStatusCode)
                    _failures = 0;
                else
                    LogFailure($"HTTP {(int)response.StatusCode}");
            }
            catch (Exception ex)
            {
                LogFailure(ex.Message);
            }
        }

        // Log the first failure and then one in every hundred, so an unreachable
        // dashboard is visible in the log without flooding it on an event night.
        private void LogFailure(string reason)
        {
            var n = Interlocked.Increment(ref _failures);
            if (n == 1 || n % 100 == 0)
                _logger.LogWarning("Dashboard notification failed ({Count} in a row): {Reason}", n, reason);
        }
    }
}
