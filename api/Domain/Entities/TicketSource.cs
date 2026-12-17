namespace Carnavacs.Api.Domain.Entities
{
    /// <summary>Where a ticket was found and burned.</summary>
    public enum TicketSource
    {
        /// <summary>Carnaval's own tables (AccesosEntradasQR / AccesosUbicacionesQR): parking passes,
        /// invitations, special events. Always checked first.</summary>
        Legacy = 0,

        /// <summary>Ticketek sale, synced into TicketekTickets and burned there.</summary>
        Ticketek = 1,

        /// <summary>All Access Quentro boxes (2026 season). Off unless QuentroApi:Enabled.</summary>
        Quentro = 2,
    }
}
