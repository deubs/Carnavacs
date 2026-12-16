using System.Text.RegularExpressions;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Domain.Helpers;

namespace Carnavacs.Api.Domain.Ticketek
{
    /// <summary>
    /// A row of TicketekTickets as the validator needs it.
    /// </summary>
    public sealed class TicketekRow
    {
        public long Barcode { get; set; }
        public string? Showname { get; set; }
        public int Status { get; set; }
        public string? Section { get; set; }
        public DateTime? UsedAt { get; set; }
        public string? UsedDevice { get; set; }
        public string? UsedRequestId { get; set; }
    }

    /// <summary>
    /// Decides what a turnstile shows for a Ticketek barcode. Pure: the SQL that finds the row
    /// and burns it lives in TicketRepository, so these rules are tested without a database.
    /// </summary>
    public static class TicketekRules
    {
        /// <summary>Ticketek status of a sold, valid ticket. Anything else is void/refunded.</summary>
        public const int ActiveStatus = 1;

        /// <summary>Ticketek barcodes are numeric and fit in a bigint (TicketekTickets.Barcode).</summary>
        public static bool TryParseBarcode(string? code, out long barcode)
        {
            barcode = 0;
            if (string.IsNullOrEmpty(code) || code.Length > 18)
                return false;
            foreach (char c in code)
                if (c < '0' || c > '9')
                    return false;
            return long.TryParse(code, out barcode) && barcode > 0;
        }

        private static readonly Regex RowMarkerRegex = new(@"^(.*?)\s*[Ff]\d+$", RegexOptions.Compiled);

        /// <summary>
        /// Sector of a Ticketek section: the text before the trailing row marker 'F&lt;digits&gt;'
        /// ("PLATEA AF12" → "PLATEA A", "PREFERENCIAL F3" → "PREFERENCIAL"); sections without one
        /// are "Popular".
        /// </summary>
        public static string SectorName(string? section)
        {
            if (string.IsNullOrWhiteSpace(section))
                return "Popular";
            var match = RowMarkerRegex.Match(section.Trim());
            if (match.Success)
            {
                var name = match.Groups[1].Value.Trim();
                if (name.Length > 0)
                    return name;
            }
            return "Popular";
        }

        /// <param name="row">The row for this barcode (tonight's show first), or null if unknown.</param>
        /// <param name="currentShow">TicketApi show name of tonight's event (Eventos.ShowName).</param>
        /// <param name="burnAttempted">False for a read-only check (Verify, Persist=false).</param>
        /// <param name="burnedNow">True when this request's conditional UPDATE marked the ticket used.</param>
        /// <param name="requestId">X-Request-Id of this scan; a retry of the scan that burned the ticket is granted again.</param>
        public static TicketValidationResult Decide(TicketekRow? row, string currentShow, bool burnAttempted, bool burnedNow,
            string? requestId = null)
        {
            var result = new TicketValidationResult { Source = TicketSource.Ticketek };

            if (row == null)
            {
                result.TicketStatus = TicketStatus.NotFound;
                result.M1 = "ENTRADA";
                result.M2 = "NO ENCONTRADA";
                return result;
            }

            result.Code = row.Barcode.ToString();
            result.TicketType = SectorName(row.Section);

            if (burnedNow)
            {
                result.TicketStatus = TicketStatus.OK;
                result.GrantedByStatus = true;
                result.M1 = "BIENVENIDO";
                result.M2 = $"PASE {result.TicketType.Truncate(11, "")}";
                return result;
            }

            if (row.Status != ActiveStatus)
            {
                result.TicketStatus = TicketStatus.Voided;
                result.M1 = "ENTRADA";
                result.M2 = "ANULADA";
                return result;
            }

            if (!string.Equals(row.Showname, currentShow, StringComparison.OrdinalIgnoreCase))
            {
                result.TicketStatus = TicketStatus.Invalid;
                result.M1 = "ENTRADA INVALIDA";
                result.M2 = "OTRA NOCHE";
                return result;
            }

            if (row.UsedAt != null && !string.IsNullOrEmpty(requestId) && row.UsedRequestId == requestId)
            {
                // Same scan retried (lost answer, VIP moved to the other replica): same answer.
                result.TicketStatus = TicketStatus.OK;
                result.IsReplay = true;
                result.M1 = "BIENVENIDO";
                result.M2 = $"PASE {result.TicketType.Truncate(11, "")}";
                return result;
            }

            if (row.UsedAt is DateTime used)
            {
                result.TicketStatus = TicketStatus.Used;
                result.UsedDate = used.ToString("HH:mm");
                result.Gate = row.UsedDevice;
                result.M1 = "INVALIDA";
                result.M2 = $"USADA-{result.UsedDate}";
                return result;
            }

            if (burnAttempted)
            {
                // The UPDATE matched nothing, yet the row read afterwards looks usable: never
                // open the gate on a ticket this request did not burn.
                result.TicketStatus = TicketStatus.Invalid;
                result.M1 = "ENTRADA";
                result.M2 = "REINTENTE";
                return result;
            }

            // Read-only check: active, tonight and unused.
            result.TicketStatus = TicketStatus.OK;
            result.M1 = "BIENVENIDO";
            result.M2 = $"PASE {result.TicketType.Truncate(11, "")}";
            return result;
        }
    }
}
