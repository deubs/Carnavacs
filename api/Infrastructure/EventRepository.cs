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

            // Legacy query for TicketekTickets + Ventas (old system)
            string legacySectorStat = @"SELECT SUBSTRING(section,1,charindex('F',section, 1)-1) Name, count(*) as Total,
                                         sum(case when estadoqrfk in (2,4)  then 0 else 1 end) as Readed
                                         FROM TicketekTickets t
                                         INNER JOIN AccesosEntradasQR qr on convert(varchar, t.barcode) =qr.QRCodigo
                                         INNER JOIN Ventas v on qr.ventaFk=v.id
                                         where status=1 and charindex('F',section, 1)>0 and v.eventofk=@eventFk
                                         group by substring(section,1,charindex('F',section, 1)-1)
                                         union
                                         select 'Popular', count(*), ISNULL(SUM(CASE WHEN estadoqrfk in (2,4) then 0 else 1 end),0) as cant2 from TicketekTickets t
                                         INNER JOIN AccesosEntradasQR qr on convert(varchar, t.barcode) =qr.QRCodigo
                                         INNER JOIN Ventas v on qr.ventaFk=v.id
                                         where status=1 and charindex('F',section, 1)=0 and v.eventofk=@eventFk";

            // Quentro query for new system tickets from QREntradasLecturas
            // EstadoQrFk = 5 means "Ingreso" (successfully entered)
            string quentroSectorStat = @"SELECT
                                    ISNULL(l.TicketType, 'Sin Sector') as Name,
                                    COUNT(*) as Total,
                                    COUNT(*) as Readed
                                  FROM QREntradasLecturas l
                                  WHERE l.QuentroCode IS NOT NULL
                                    AND l.EstadoQrFk = 5
                                    AND CAST(l.Fecha AS DATE) = CAST(@eventDate AS DATE)
                                  GROUP BY l.TicketType";

            // Get legacy results
            var legacyResult = await Connection.QueryAsync<Sector>(legacySectorStat, new { eventFk = ev.Id }, Transaction);

            // Get Quentro results
            var quentroResult = await Connection.QueryAsync<Sector>(quentroSectorStat, new { eventDate = ev.Fecha }, Transaction);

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

            // Split counts by source: quentro (QuentroCode not null) vs collaborator (legacy)
            string statsQuery = @"SELECT COUNT(*) as Total, qre.EstadoQrFk as StatusId, s.Nombre as StatusName,
                                         CASE WHEN qre.QuentroCode IS NOT NULL THEN 'quentro' ELSE 'collaborator' END as Source
                                  FROM QREntradasLecturas qre
                                  INNER JOIN EstadosQR s ON qre.EstadoQrFk = s.Id
                                  WHERE qre.Fecha >= @fechaInicio
                                    AND qre.Fecha <= @fechaFin
                                  GROUP BY qre.EstadoQrFk, s.Nombre,
                                           CASE WHEN qre.QuentroCode IS NOT NULL THEN 'quentro' ELSE 'collaborator' END";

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