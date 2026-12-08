using Carnavacs.Api.Domain.Entities;

namespace Carnavacs.Api.Infrastructure.Interfaces
{
    public interface ITicketRepository : IRepository<Ticket>
    {
        /// <summary>Newest Ticketek UpdatedAt stored for a show, or null when none is stored yet.</summary>
        Task<DateTime?> GetLastSyncAsync(string showName);

        /// <summary>
        /// Mark ticket as used, or count retry if already used
        /// </summary>
        /// <param name="code">Ticket code (barcode or qr)</param>
        /// <param name="device">Device identifier that read the ticket</param>
        /// <param name="validation">Result of the validation that preceded this call</param>
        /// <returns>false when the ticket was granted as "enabled" but another scan burned it first</returns>
        Task<bool> UseAsync(string code, string? device, TicketValidationResult validation);

        /// <summary>
        /// Log the read of an external ticket (Ticketek, Quentro), which is burned in its own
        /// table or system and logged by code instead of local ticket id.
        /// </summary>
        /// <param name="code">External ticket code</param>
        /// <param name="device">Device identifier that read the ticket</param>
        /// <param name="status">The ticket status from validation</param>
        /// <param name="ticketType">Ticket type/sector</param>
        Task LogExternalAsync(string code, string? device, TicketStatus status, string? ticketType = null, string? requestId = null);

        /// <summary>
        /// Validate ticket and mark it as used, if persist is true, the ticket will be saved. 
        /// </summary>
        /// <param name="code">ticket code. a barcode or qr scan</param>
        /// <param name="readOnly">If true, only check validity without marking as used </param>
        /// <param name="deviceId">Device/gate identifier (client IP)</param>
        /// <param name="requestId">X-Request-Id of the scan (optional): retries of a granted scan are granted again</param>
        /// <returns>Validation result</returns>
        Task<TicketValidationResult> ValidateAsync(string code, bool readOnly = false, string? deviceId = null, string? requestId = null);
    }
}
