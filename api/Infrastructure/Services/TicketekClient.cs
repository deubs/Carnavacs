using System.Globalization;
using Carnavacs.Api.Domain.Entities.Ticketek;

namespace Carnavacs.Api.Infrastructure.Services
{
    /// <summary>
    /// Ticketek integration API (TicketApi:BaseUrl): pages of tickets of one show changed since a date.
    /// </summary>
    public class TicketekClient
    {
        private readonly HttpClient _http;
        private readonly IConfiguration _configuration;

        public TicketekClient(HttpClient http, IConfiguration configuration)
        {
            _http = http;
            _configuration = configuration;
        }

        /// <summary>Query string the 2025 integration used: showname, updatedAt_gte, _id_next.</summary>
        public static string BuildUrl(string baseUrl, string showName, DateTime updatedSince, string? nextId)
        {
            // Minute precision, in the same clock as the UpdatedAt values the API returns (they are
            // stored unchanged and read back from TicketekTickets). '/' is quoted: unquoted it is the
            // culture's date separator, not a literal slash.
            string since = updatedSince.ToString("yyyy'/'MM'/'dd HH:mm", CultureInfo.InvariantCulture);
            string url = $"{baseUrl}?showname={Uri.EscapeDataString(showName)}&updatedAt_gte={Uri.EscapeDataString(since)}";
            if (!string.IsNullOrEmpty(nextId))
                url += $"&_id_next={Uri.EscapeDataString(nextId)}";
            return url;
        }

        public async Task<ApiResponse?> GetPageAsync(string showName, DateTime updatedSince, string? nextId, CancellationToken ct)
        {
            var url = BuildUrl(_configuration["TicketApi:BaseUrl"]!, showName, updatedSince, nextId);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("x-api-key", _configuration["TicketApi:ApiKey"]);
            using var response = await _http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<ApiResponse>(cancellationToken: ct);
        }
    }
}
