using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure.Interfaces;
using Dapper;
using System.Data;

namespace Carnavacs.Api.Infrastructure
{
    internal class EventRepository : RepositoryBase, IEventRepository
    {
        public EventRepository(IDbTransaction transaction)
            : base(transaction)
        {
        }

        public async Task<IReadOnlyList<Event>> GetAllAsync()
        {
            var query = "SELECT ev.* FROM Eventos ev INNER JOIN Espectaculos e ON ev.EspectaculoFk=e.id WHERE E.habilitado=@Enabled order by fecha";
            var events = await Connection.QueryAsync<Event>(query, new { Enabled = 1 }, Transaction);
            return events.ToList();
        }

        public async Task<Event> GetByIdAsync(long id)
        {
            var result = await Connection.QuerySingleOrDefaultAsync<Event>("SELECT * FROM [Eventos] (NOLOCK) WHERE [Id] = @Id", new { Id = id }, Transaction);
            return result;
        }

        public async Task<Event?> GetCurrentAsync()
        {
            // Get current event from the current enabled Espectaculos (show/edition)
            var query = @"SELECT TOP 1 ev.* 
                          FROM Eventos ev 
                          INNER JOIN Espectaculos e ON ev.EspectaculoFk = e.id 
                          WHERE ev.habilitado = 1 
                            AND e.habilitado = 1 
                            AND ev.FechaFin > @dt 
                          ORDER BY ev.Fecha";
            var result = await Connection.QueryFirstOrDefaultAsync<Event>(query, new { dt = DateTime.Now }, Transaction);
            return result;
        }

        public async Task<List<Sector>> GetBySectorAsync(int? eventId)
        {
            Event? ev = await this.GetEventByIdAsync(eventId);
            if (ev == null)
                return new List<Sector>();

            // Ticketek (2025 onwards): sold = active tickets of the night's show, read = burned.
            // Sector = section up to the row marker 'F' ("PLATEA AF12" -> "PLATEA A"), else Popular.
            string ticketekSectorStat = @"SELECT s.Name, COUNT(*) AS Total, SUM(CASE WHEN s.UsedAt IS NULL THEN 0 ELSE 1 END) AS Readed
                                          FROM (SELECT CASE WHEN CHARINDEX('F', Section) > 1
                                                            THEN RTRIM(LEFT(Section, CHARINDEX('F', Section) - 1))
                                                            ELSE 'Popular' END AS Name, UsedAt
                                                FROM TicketekTickets
                                                WHERE Showname = @show AND Status = 1) s
                                          GROUP BY s.Name";

            // Quentro (2026 season): reads logged by code. Ticketek reads are logged the same
            // way, so codes that are Ticketek barcodes are left out to avoid counting them twice.
            string quentroSectorStat = @"SELECT
                                    ISNULL(l.TicketType, 'Sin Sector') as Name,
                                    COUNT(*) as Total,
                                    COUNT(*) as Readed
                                  FROM QREntradasLecturas l
                                  WHERE l.QuentroCode IS NOT NULL
                                    AND l.EstadoQrFk = 5
                                    AND l.Fecha >= @fechaInicio
                                    AND l.Fecha <= @fechaFin
                                    AND NOT EXISTS (SELECT 1 FROM TicketekTickets t
                                                    WHERE CONVERT(varchar(20), t.Barcode) = l.QuentroCode)
                                  GROUP BY l.TicketType";

            var legacyResult = await Connection.QueryAsync<Sector>(ticketekSectorStat, new { show = ev.ShowName ?? "" }, Transaction);
            var quentroResult = await Connection.QueryAsync<Sector>(quentroSectorStat,
                new { fechaInicio = ev.Fecha.Subtract(TimeSpan.FromMinutes(600)), fechaFin = ev.FechaFin }, Transaction);

            // Combine both results
            var combinedResult = legacyResult.ToList();
            combinedResult.AddRange(quentroResult);

            return combinedResult.OrderBy(s => s.Name).ToList();
        }
        public Task<string> AddAsync(Event entity)
        {
            throw new NotImplementedException();
        }

        public Task<string> UpdateAsync(Event entity)
        {
            throw new NotImplementedException();
        }

        public Task<string> DeleteAsync(long id)
        {
            throw new NotImplementedException();
        }

     
        public async Task<EventStats> GetStatsAsync(int? eventId)
        {
            EventStats stats = new EventStats();
            Event? ev = await GetEventByIdAsync(eventId);
            if (ev == null)
                return stats; // no current event: empty stats instead of an error
            stats.EventId = ev.Id;

            // Use date range from event start (Fecha) to event end (FechaFin)
            // Gates open 2-3 hours before Fecha and close at FechaFin
            // This prevents mixing tickets from consecutive events

            // Split counts by source: external (Ticketek/Quentro, logged by code) vs collaborator (legacy)
            string statsQuery = @"SELECT COUNT(*) as Total, qre.EstadoQrFk as StatusId, s.Nombre as StatusName,
                                         CASE WHEN qre.QuentroCode IS NOT NULL THEN 'external' ELSE 'collaborator' END as Source
                                  FROM QREntradasLecturas qre
                                  INNER JOIN EstadosQR s ON qre.EstadoQrFk = s.Id
                                  WHERE qre.Fecha >= @fechaInicio
                                    AND qre.Fecha <= @fechaFin
                                  GROUP BY qre.EstadoQrFk, s.Nombre,
                                           CASE WHEN qre.QuentroCode IS NOT NULL THEN 'external' ELSE 'collaborator' END";

            var r = await Connection.QueryAsync<TicketStat>(statsQuery, new { fechaInicio = ev.Fecha.Subtract(TimeSpan.FromMinutes(600)), fechaFin = ev.FechaFin }, Transaction);
            stats.TicketStats = r.ToList();

            // Single query for gates/devices - counts ALL successful entries per device during event
            string gateQuery = @"SELECT ad.Id DeviceId, ad.NroSerie DeviceName, ad.NombreAmigable FriendlyName, COUNT(*) PeopleCount,
                                        pi.Id GateId, pi.SobreNombre GateNickName
                                 FROM QREntradasLecturas qre
                                 INNER JOIN AccesosDispositivos ad ON qre.AccesoDispositivoFk = ad.Id
                                 INNER JOIN PuertaIngreso pi ON pi.Id = ad.PuertaIngresoId
                                 WHERE qre.EstadoQrFk = 5
                                   AND qre.Fecha >= @fechaInicio
                                   AND qre.Fecha <= @fechaFin
                                 GROUP BY pi.Id, ad.Id, ad.NroSerie, ad.NombreAmigable, pi.SobreNombre";

            var gateStats = await Connection.QueryAsync<AccessDeviceInfo>(gateQuery, new { fechaInicio = ev.Fecha.Subtract(TimeSpan.FromMinutes(600)), fechaFin = ev.FechaFin }, Transaction);

            foreach (var res in gateStats)
            {
                var g = stats.Gates.FirstOrDefault(x => x.GateId == res.GateId);
                if (g == null)
                {
                    g = new GateInfo { GateId = res.GateId, GateName = res.GateNickName };
                    stats.Gates.Add(g);
                }
                g.AccessDevices.Add(res);
            }

            // Count remaining enabled QR codes (estadoqrfk=2) from both tables.
            // Includes QRs from past events that are still valid (not yet used).
            string collaboratorRemainingQuery = @"SELECT COUNT(*) FROM (
                                                    SELECT e.Id FROM AccesosEntradasQR e
                                                    INNER JOIN Ventas v ON e.VentaFk = v.Id
                                                    WHERE e.EstadoQrFk = 2 AND v.eventofk <= @eventFk
                                                    UNION ALL
                                                    SELECT e.Id FROM AccesosUbicacionesQR e
                                                    INNER JOIN Ventas v ON e.VentaFk = v.Id
                                                    WHERE e.EstadoQrFk = 2 AND v.eventofk <= @eventFk
                                                  ) AS remaining";
            stats.CollaboratorRemaining = await Connection.ExecuteScalarAsync<int>(collaboratorRemainingQuery, new { eventFk = ev.Id }, Transaction);

            // Ticketek tickets sold for this night and how many have entered.
            var ticketek = await Connection.QuerySingleAsync<(int Sold, int Used)>(
                @"SELECT COUNT(*), ISNULL(SUM(CASE WHEN UsedAt IS NULL THEN 0 ELSE 1 END), 0)
                  FROM TicketekTickets WHERE Showname = @show AND Status = 1",
                new { show = ev.ShowName ?? "" }, Transaction);
            stats.TicketekSold = ticketek.Sold;
            stats.TicketekUsed = ticketek.Used;

            return stats;
        }

        private async Task<Event?> GetEventByIdAsync(int? eventId)
        {
            Event? ev;
            if (!eventId.HasValue)
            {
                ev = await this.GetCurrentAsync();
            }
            else
            {
                ev = await this.GetByIdAsync(eventId.Value);
            }

            return ev;
        }
    }
}