using System.Text.Json.Serialization;

namespace Carnavacs.Api.Domain.Entities
{
    public class TicketValidationResult
    {
        public string M1 { get; set; }
        public string M2 { get; set; }

        public TicketStatus TicketStatus { get; set; } = TicketStatus.NotFound;
        public int TicketId { get; set; } = 0;
        public bool IsValid => TicketStatus == TicketStatus.OK;
        public bool Exists => TicketStatus != TicketStatus.NotFound;
        
        /// <summary>
        /// Date/time when the ticket was used (for used tickets)
        /// </summary>
        public string? UsedDate { get; set; }
        
        /// <summary>
        /// Gate where the ticket was used (for used tickets)
        /// </summary>
        public string? Gate { get; set; }

        /// <summary>
        /// Which system the ticket belongs to. Serialized as text for the dashboard; devices ignore it.
        /// </summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public TicketSource Source { get; set; } = TicketSource.Legacy;

        /// <summary>
        /// The read is logged by code (QREntradasLecturas.QuentroCode), not by local ticket id.
        /// </summary>
        [JsonIgnore]
        public bool IsExternal => Source != TicketSource.Legacy;

        /// <summary>
        /// The ticket code (for external tickets that have no local TicketId)
        /// </summary>
        [JsonIgnore]
        public string? Code { get; set; }

        /// <summary>
        /// Ticket type/sector of an external ticket (Ticketek section, Quentro ticket type)
        /// </summary>
        [JsonIgnore]
        public string? TicketType { get; set; }

        /// <summary>
        /// True when the ticket was granted because its status was "enabled" (single use).
        /// Such a grant only stands if this request is the one that burns the ticket.
        /// </summary>
        [JsonIgnore]
        public bool GrantedByStatus { get; set; } = false;

        /// <summary>
        /// This scan's X-Request-Id: stored with the burn so a retry is recognized by any replica.
        /// </summary>
        [JsonIgnore]
        public string? RequestId { get; set; }

        /// <summary>
        /// A retry of a scan that was already granted (same X-Request-Id): answered as granted
        /// again, nothing is burned or logged a second time.
        /// </summary>
        [JsonIgnore]
        public bool IsReplay { get; set; }

        [JsonIgnore]
        public bool Persist => Exists && !IsReplay && TicketStatus != TicketStatus.Voided && 
                    TicketStatus != TicketStatus.VoidPending && 
                    TicketStatus != TicketStatus.Invalid;
    }
}
