namespace Carnavacs.Api.Infrastructure
{
    /// <summary>
    /// Which ticket systems the validator consults after Carnaval's own tables (always on).
    /// </summary>
    public sealed class TicketSources
    {
        public static readonly TicketSources Default = new() { TicketekEnabled = true, QuentroEnabled = false };

        /// <summary>TicketApi:Enabled (default true): look up barcodes in TicketekTickets.</summary>
        public bool TicketekEnabled { get; init; }

        /// <summary>QuentroApi:Enabled (default false): ask the Quentro boxes as a last resort.</summary>
        public bool QuentroEnabled { get; init; }

        public static TicketSources FromConfiguration(IConfiguration config) => new()
        {
            TicketekEnabled = config.GetValue<bool?>("TicketApi:Enabled") ?? true,
            QuentroEnabled = config.GetValue<bool?>("QuentroApi:Enabled") ?? false,
        };
    }
}
