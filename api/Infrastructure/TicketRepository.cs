using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Domain.Helpers;
using Carnavacs.Api.Domain.Ticketek;
using Carnavacs.Api.Infrastructure.Interfaces;
using Dapper;
using System.Data;

namespace Carnavacs.Api.Infrastructure
{
    internal class TicketRepository : RepositoryBase, ITicketRepository
    {
        private readonly IQuentroApiClient? _quentroApiClient;
        private readonly TicketSources _sources;

        public TicketRepository(IDbTransaction transaction, TicketSources? sources = null, IQuentroApiClient? quentroApiClient = null)
            : base(transaction)
        {
            _sources = sources ?? TicketSources.Default;
            _quentroApiClient = _sources.QuentroEnabled ? quentroApiClient : null;
        }

        /// <summary>
        /// Get All Enabled tickets
        /// </summary>
        /// <returns></returns>
        public async Task<IReadOnlyList<Ticket>> GetAllAsync()
        {
            var eventRepo = new EventRepository(Transaction);
            var currentEvent = await eventRepo.GetCurrentAsync();
            if (currentEvent == null)
                return new List<Ticket>();

            string query = @"SELECT e.Id, QRCodigo as Code, EstadoQrFk StatusId 
                             FROM AccesosEntradasQR e 
                             INNER JOIN Ventas v ON e.VentaFk = v.Id 
                             WHERE EstadoQrFk=@ticketStatus AND V.EstadoVentaFk = @orderStatus AND v.eventofk=@eventId
                             UNION
                             SELECT e.Id, QRCodigo as Code, EstadoQrFk StatusId 
                             FROM AccesosUbicacionesQR e 
                             INNER JOIN Ventas v ON e.VentaFk = v.Id 
                             WHERE EstadoQrFk=@ticketStatus AND V.EstadoVentaFk = @orderStatus AND v.eventofk=@eventId";

            var tickets = await Connection.QueryAsync<Ticket>(query, new
            {
                ticketStatus = TicketStatus.OK.Id,
                orderStatus = (int)OrderStatuses.OK,
                eventId = currentEvent.Id
            }, Transaction);
            return tickets.ToList();
        }

        public async Task<Ticket> GetByIdAsync(long id)
        {
            string query = @"SELECT Id, QRCodigo as Code, EstadoQrFk StatusId FROM AccesosEntradasQR WHERE Id=@Id
                             UNION
                             SELECT Id, QRCodigo as Code, EstadoQrFk StatusId FROM AccesosUbicacionesQR WHERE Id=@Id";
            return await Connection.QuerySingleAsync<Ticket>(query, new { Id = id }, Transaction);
        }

        private async Task<Ticket?> GetByCodeAsync(string code)
        {
            // InUbicaciones records which table the row came from: the burn must update that table.
            string query = @"SELECT e.Id, QRCodigo as Code, EstadoQrFk StatusId, VentaFK, CAST(0 AS bit) AS InUbicaciones
                             FROM AccesosEntradasQR e WHERE e.QrCodigo=@code
                             UNION ALL
                             SELECT e.Id, QRCodigo as Code, EstadoQrFk StatusId, VentaFK, CAST(1 AS bit) AS InUbicaciones
                             FROM AccesosUbicacionesQR e WHERE e.QrCodigo=@code";
            return await Connection.QueryFirstOrDefaultAsync<Ticket>(query, new { code }, Transaction);
        }

        public Task<string> AddAsync(Ticket entity)
        {
            throw new NotImplementedException();
        }

        public async Task<string> UpdateAsync(Ticket entity)
        {
            return await BurnAsync(entity) ? "ok" : "unchanged";
        }

        /// <summary>
        /// Marks an enabled ticket as used in a single statement. The status condition is part
        /// of the UPDATE, so of two concurrent scans of the same ticket only one can succeed.
        /// </summary>
        /// <returns>true when this call changed the ticket from enabled to used</returns>
        private async Task<bool> BurnAsync(Ticket entity)
        {
            // By the table the ticket was read from, not by its code prefix: a code in
            // AccesosEntradasQR may start with any digits (e.g. a copied Ticketek barcode).
            string table = entity.InUbicaciones ? "AccesosUbicacionesQR" : "AccesosEntradasQR";
            string upd = $"UPDATE {table} SET EstadoQrFk = @used WHERE Id = @Id AND EstadoQrFk IN (@emmited, @ok);";
            int rows = await Connection.ExecuteAsync(upd, new
            {
                used = TicketStatus.Used.Id,
                emmited = TicketStatus.Emmited.Id,
                ok = TicketStatus.OK.Id,
                Id = entity.Id
            }, Transaction);
            return rows == 1;
        }

        /// <summary>
        /// Serializes validations of one ticket until the transaction ends. Without it, two
        /// turnstiles reading the same code can both see "enabled" (or both see a free pass in a
        /// multi-pass quota) before either one writes.
        /// </summary>
        private async Task LockTicketAsync(Ticket ticket)
        {
            const string sql = @"DECLARE @r int;
                                 EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                                                         @LockOwner = 'Transaction', @LockTimeout = 3000;
                                 SELECT @r;";
            int r = await Connection.ExecuteScalarAsync<int>(sql, new { resource = $"qr-ticket-{(ticket.InUbicaciones ? "u" : "e")}-{ticket.Id}" }, Transaction);
            if (r < 0)
                throw new TimeoutException($"Could not lock ticket {ticket.Id} for validation (sp_getapplock returned {r})");
        }

        public Task<string> DeleteAsync(long id)
        {
            throw new NotImplementedException();
        }

        public async Task<bool> UseAsync(string code, string? deviceId, TicketValidationResult validation)
        {
            Ticket qr = await this.GetByCodeAsync(code)
                ?? throw new InvalidOperationException("UseAsync called for a ticket that is not in the local tables");
            bool wasEnabled = qr.Enabled;
            bool burned = wasEnabled && await this.BurnAsync(qr);

            // The validation said OK because the ticket was enabled, but the burn found it already
            // used: a concurrent scan won. Reusable tickets (master, multi-pass) are granted on
            // their own rules and do not depend on the burn.
            bool lostRace = validation.IsValid && validation.GrantedByStatus && !burned;

            var gateRepo = new GateRepository(Transaction);
            AccessDevice device = await gateRepo.GetDeviceAsync(deviceId ?? "API");

            TicketLog log = new TicketLog
            {
                AccesoDispositivoFk = device.Id,
                EstadoQrFk = burned ? TicketStatus.Used.Id : TicketStatus.Retry.Id,
                QrEntradaFk = qr.Id,
                RequestId = validation.RequestId
            };
            await gateRepo.LogEntryAsync(log);
            return !lostRace;
        }

        public async Task LogExternalAsync(string code, string? deviceId, TicketStatus status, string? ticketType = null, string? requestId = null)
        {
            var gateRepo = new GateRepository(Transaction);
            AccessDevice device = await gateRepo.GetDeviceAsync(deviceId ?? "API");

            TicketLog log = new TicketLog
            {
                AccesoDispositivoFk = device.Id,
                EstadoQrFk = status.Id == TicketStatus.OK.Id ? TicketStatus.Used.Id : TicketStatus.Retry.Id,
                QrEntradaFk = null,
                QuentroCode = code,
                TicketType = ticketType,
                RequestId = requestId
            };
            await gateRepo.LogEntryAsync(log);
        }

        public async Task<TicketValidationResult> ValidateAsync(string code, bool readOnly = false, string? deviceId = null, string? requestId = null)
        {
            var result = await ValidateCoreAsync(code, readOnly, deviceId, requestId);
            result.RequestId = requestId;
            return result;
        }

        private async Task<TicketValidationResult> ValidateCoreAsync(string code, bool readOnly, string? deviceId, string? requestId)
        {
            TicketValidationResult result = new TicketValidationResult();

            var eventRepo = new EventRepository(Transaction);
            var currentEvent = await eventRepo.GetCurrentAsync();

            // Off-season, or the event list was not loaded: nothing can be admitted.
            if (currentEvent == null)
            {
                result.TicketStatus = TicketStatus.Invalid;
                result.M1 = "SIN EVENTO";
                result.M2 = "ACTIVO";
                return result;
            }

            // 1. Carnaval's own tickets (parking, invitations, special events) always come first.
            Ticket? qr = await this.GetByCodeAsync(code);

            if (qr == null)
            {
                // 2. Ticketek sale, synced into TicketekTickets.
                if (_sources.TicketekEnabled && TicketekRules.TryParseBarcode(code, out long barcode))
                {
                    var ticketek = await ValidateWithTicketekAsync(barcode, readOnly, currentEvent, deviceId, requestId);
                    if (ticketek.Exists || _quentroApiClient == null)
                        return ticketek;
                }

                // 3. Quentro boxes, only when enabled (QuentroApi:Enabled).
                if (_quentroApiClient != null)
                    return await ValidateWithQuentroAsync(code, readOnly, currentEvent, deviceId);

                return new TicketValidationResult
                {
                    TicketStatus = TicketStatus.NotFound,
                    M1 = "ENTRADA",
                    M2 = "NO ENCONTRADA"
                };
            }

            if (!readOnly)
            {
                // Take the per-ticket lock, then read the status again: it may have changed
                // while this request was waiting for the lock.
                await LockTicketAsync(qr);
                qr = await this.GetByCodeAsync(code)
                    ?? throw new InvalidOperationException("Ticket disappeared during validation");
            }

            result.TicketId = qr.Id;

            Venta venta = await Connection.QuerySingleAsync<Venta>("SELECT Id, nombre, eventoFk FROM ventas WHERE id=@ventafk", new { ventafk = qr.VentaFK }, Transaction);
            bool eventoOk = (venta.EventoFk == currentEvent.Id) || qr.Reusable();

            if (qr.Enabled)
            {
                if (eventoOk)
                {
                    result.TicketStatus = TicketStatus.OK;
                    result.GrantedByStatus = true;
                    result.M1 = "BIENVENIDO";
                    result.M2 = $"ADELANTE - {venta.Nombre.Truncate(9)}";
                }
                else
                {
                    result.TicketStatus = TicketStatus.Invalid;
                    result.M1 = "ENTRADA INVALIDA";
                    result.M2 = "OTRA NOCHE";
                }
                return result;
            }

            if (qr.Master)
            {
                result.TicketStatus = new TicketStatus(TicketStatuses.OK);
                result.M1 = "BIENVENIDO";
                result.M2 = $"MULTI {venta.Nombre.Truncate(10)}";
                return result;
            }

            //check quota
            if (qr.Multi)
            {
                int qrType = (int)qr.GetType();
                string qrQuota = "SELECT quota FROM Eventos_TipoEntradas WHERE eventoFk = @evId AND TipoEntradaFk = @qrType";

                int quota = await Connection.QueryFirstOrDefaultAsync<int?>(qrQuota, new { evId = venta.EventoFk, qrType }, Transaction) ?? 0;
                string usedCountQuery = "SELECT COUNT(*) FROM QREntradasLecturas WHERE QREntradaFk = @qrId AND Fecha >= @dt";
                int usedCount = await Connection.QuerySingleAsync<int>(usedCountQuery, new { qrId = result.TicketId, dt = currentEvent.Fecha.Date }, Transaction);

                if (usedCount < quota)
                {
                    result.TicketStatus = new TicketStatus(TicketStatuses.OK);
                    result.M1 = $"BIENVENIDO {venta.Nombre.Truncate(9)}";
                    result.M2 = $"RESTAN {quota - usedCount - 1} PASES";
                    return result;
                }
            }

            // The same scan retried after it burned the ticket (answer lost, or the VIP moved to
            // another replica whose memory has no record of it): same answer, nothing written.
            if (!string.IsNullOrEmpty(requestId) && !qr.Enabled && await WasGrantedToAsync(qr.Id, requestId))
            {
                result.TicketStatus = TicketStatus.OK;
                result.IsReplay = true;
                result.M1 = "BIENVENIDO";
                result.M2 = $"ADELANTE - {venta.Nombre.Truncate(9)}";
                return result;
            }

            if (qr.Void)
            {
                result.TicketStatus = new TicketStatus(TicketStatuses.Voided);
                result.M1 = "ENTRADA";
                result.M2 = "ANULADA";
                return result;
            }

            result.TicketStatus = new TicketStatus(TicketStatuses.Used);
            string msg = "USADA";
            // Oldest read first: that is the moment the ticket was used; later rows are retries.
            string lastUsedQuery = "SELECT TOP 1 fecha FROM QREntradasLecturas WHERE QREntradaFk = @qrId ORDER BY FECHA";
            DateTime lastUsed = await Connection.QuerySingleOrDefaultAsync<DateTime>(lastUsedQuery, new { qrId = result.TicketId }, Transaction);
            if (lastUsed > currentEvent.Fecha.Date)
            {
                msg += "-" + lastUsed.ToString("HH:mm");
                result.UsedDate = lastUsed.ToString("HH:mm");
            }

            result.M1 = "INVALIDA";
            result.M2 = msg;

            return result;
        }

        /// <summary>
        /// Ticketek ticket: one conditional UPDATE burns it (only an active, unused ticket of
        /// tonight's show matches), so two turnstiles scanning the same barcode cannot both win.
        /// The row is read afterwards only to explain a refusal.
        /// </summary>
        private async Task<bool> WasGrantedToAsync(int ticketId, string requestId)
        {
            const string sql = @"SELECT COUNT(*) FROM QREntradasLecturas
                                 WHERE QrEntradaFk = @ticketId AND RequestId = @requestId AND EstadoQrFk = @used";
            return await Connection.ExecuteScalarAsync<int>(sql,
                new { ticketId, requestId, used = TicketStatus.Used.Id }, Transaction) > 0;
        }

        private async Task<TicketValidationResult> ValidateWithTicketekAsync(long barcode, bool readOnly, Event currentEvent, string? deviceId, string? requestId)
        {
            string show = currentEvent.ShowName ?? "";
            bool burned = false;

            if (!readOnly && show.Length > 0)
            {
                const string burn = @"UPDATE TicketekTickets
                                      SET UsedAt = @now, UsedDevice = @device, UsedRequestId = @requestId
                                      WHERE Barcode = @barcode AND Showname = @show
                                        AND Status = @active AND UsedAt IS NULL;";
                int rows = await Connection.ExecuteAsync(burn, new
                {
                    now = DateTime.Now,
                    device = (deviceId ?? "API").Truncate(64),
                    requestId,
                    barcode,
                    show,
                    active = TicketekRules.ActiveStatus
                }, Transaction);
                burned = rows > 0;
            }

            // Tonight's row first; otherwise any row with this barcode (another night, voided).
            const string read = @"SELECT TOP 1 Barcode, Showname, Status, Section, UsedAt, UsedDevice, UsedRequestId
                                  FROM TicketekTickets
                                  WHERE Barcode = @barcode
                                  ORDER BY CASE WHEN Showname = @show THEN 0 ELSE 1 END,
                                           CASE WHEN Status = @active THEN 0 ELSE 1 END";
            var row = await Connection.QueryFirstOrDefaultAsync<TicketekRow>(read,
                new { barcode, show, active = TicketekRules.ActiveStatus }, Transaction);

            return TicketekRules.Decide(row, show, burnAttempted: !readOnly, burnedNow: burned, requestId);
        }

        /// <summary>
        /// Validate ticket using Quentro API (for tickets from the new system)
        /// </summary>
        /// <param name="code">Ticket code</param>
        /// <param name="readOnly">If true, use /check endpoint; if false, use /validate endpoint</param>
        /// <param name="currentEvent">Current event for date comparison</param>
        /// <param name="deviceId">Device/gate identifier to pass to Quentro API</param>
        private async Task<TicketValidationResult> ValidateWithQuentroAsync(string code, bool readOnly, Event? currentEvent = null, string? deviceId = null)
        {
            var result = new TicketValidationResult
            {
                Source = TicketSource.Quentro,
                Code = code
            };

            if (_quentroApiClient == null)
            {
                result.TicketStatus = TicketStatus.NotFound;
                result.M1 = "ENTRADA";
                result.M2 = "NO ENCONTRADA";
                return result;
            }

            // Get the gate name from the device
            string gateName = "API";
            if (!string.IsNullOrEmpty(deviceId))
            {
                var gateRepo = new GateRepository(Transaction);
                var device = await gateRepo.GetDeviceAsync(deviceId);
                gateName = device.NroSerie ?? deviceId;
            }

            // Use /check for read-only (Verify), /validate to mark as used (Validate)
            var quentroResponse = readOnly
                ? await _quentroApiClient.CheckAsync(code, null, gateName)
                : await _quentroApiClient.ValidateAsync(code, null, gateName);

            if (quentroResponse == null)
            {
                result.TicketStatus = TicketStatus.NotFound;
                result.M1 = "ENTRADA";
                result.M2 = "NO ENCONTRADA";
                return result;
            }

            // Capture ticket type/sector from Quentro response
            result.TicketType = quentroResponse.TicketType;

            var statusCode = quentroResponse.Status ?? quentroResponse.Code;

            if (quentroResponse.Valid)
            {
                result.TicketStatus = TicketStatus.OK;
                result.M1 = quentroResponse.M1 ?? "BIENVENIDO";
                result.M2 = quentroResponse.M2 ?? "ADELANTE";
            }
            else
            {
                result.TicketStatus = MapQuentroStatus(statusCode);
                result.M1 = quentroResponse.M1 ?? "ENTRADA";

                // Capture usage info from Quentro API response
                if (result.TicketStatus == TicketStatus.Used)
                {
                    result.UsedDate = quentroResponse.UsedDate;
                    result.Gate = quentroResponse.Gate;

                    // If Quentro didn't return usage info, check our local log
                    if (string.IsNullOrEmpty(result.UsedDate))
                    {
                        await PopulateUsageInfoFromLocalLog(result, code, currentEvent);
                    }

                    // Build M2 message similar to old system: "USADA-17:36"
                    string msg = TranslateToSpanish(quentroResponse.M2 ?? quentroResponse.Message ?? "USADA");
                    if (!string.IsNullOrEmpty(result.UsedDate) && !msg.Contains(result.UsedDate))
                    {
                        msg += "-" + result.UsedDate;
                    }
                    result.M2 = msg;
                }
                else
                {
                    result.M2 = TranslateToSpanish(quentroResponse.M2 ?? quentroResponse.Message ?? statusCode);
                }
            }

            return result;
        }

        /// <summary>
        /// Query the local QREntradasLecturas table for Quentro ticket usage info
        /// </summary>
        private async Task PopulateUsageInfoFromLocalLog(TicketValidationResult result, string code, Event? currentEvent)
        {
            string query = @"SELECT TOP 1 l.Fecha, d.NroSerie as DeviceName
                             FROM QREntradasLecturas l
                             LEFT JOIN AccesosDispositivos d ON l.AccesoDispositivoFk = d.Id
                             WHERE l.QuentroCode = @code
                             ORDER BY l.Fecha";

            var logEntry = await Connection.QueryFirstOrDefaultAsync<(DateTime Fecha, string? DeviceName)>(
                query, new { code }, Transaction);

            if (logEntry.Fecha != default)
            {
                if (currentEvent == null || logEntry.Fecha > currentEvent.Fecha.Date)
                {
                    result.UsedDate = logEntry.Fecha.ToString("HH:mm");
                }
                result.Gate = logEntry.DeviceName;
            }
        }

        /// <summary>
        /// Map Quentro API status string to local TicketStatus
        /// </summary>
        private static TicketStatus MapQuentroStatus(string? status)
        {
            return status?.ToUpperInvariant() switch
            {
                "USED" => TicketStatus.Used,
                "VOIDED" => TicketStatus.Voided,
                "VOID" => TicketStatus.OK, // Treat void tickets as valid
                "INVALID" => TicketStatus.Invalid,
                "OK" => TicketStatus.OK,
                _ => TicketStatus.NotFound
            };
        }

        /// <summary>
        /// Translate Quentro status/message codes to Spanish
        /// </summary>
        private static string TranslateToSpanish(string? message)
        {
            if (string.IsNullOrEmpty(message)) return "INVALIDA";

            return message.ToUpperInvariant() switch
            {
                "ACCESS_NOT_FOUND" => "NO ENCONTRADA",
                "NOT_FOUND" => "NO ENCONTRADA",
                "USED" => "USADA",
                "VOIDED" => "ANULADA",
                "VOID" => "ANULADA",
                "INVALID" => "INVALIDA",
                "OK" => "ADELANTE",
                "WELCOME" => "BIENVENIDO",
                "VALID" => "VALIDA",
                "EXPIRED" => "EXPIRADA",
                "NOT_YET_VALID" => "AUN NO VALIDA",
                "WRONG_SECTOR" => "SECTOR INCORRECTO",
                "WRONG_EVENT" => "EVENTO INCORRECTO",
                _ => message // Return original if no translation
            };
        }

        public async Task<DateTime?> GetLastSyncAsync(string showName)
        {
            // Newest change already stored for this show. (The old query ordered by the Mongo id
            // string and ignored the show, so a new night could start from another show's date.)
            const string query = "SELECT MAX(UpdatedAt) FROM TicketekTickets WHERE Showname = @showName";
            return await Connection.ExecuteScalarAsync<DateTime?>(query, new { showName }, Transaction);
        }
    }
}
