using Carnavacs.Api.Domain;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure.Interfaces;
using Carnavacs.Api.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace Carnavacs.Api.Controllers
{
    [Authorize(Policy = "RequireApiKey")]
    public class TicketController : BaseApiController
    {
        /// <summary>
        /// Header a device sends with a value that is unique per scan and repeated on retries.
        /// </summary>
        public const string RequestIdHeader = "X-Request-Id";
        private static readonly TimeSpan IdempotencyWindow = TimeSpan.FromSeconds(60);
        private const int MaxCodeLength = 128;

        private readonly IUnitOfWork _unitOfWork;
        private readonly ILogger<TicketController> _logger;
        private readonly IConfiguration _configuration;
        private readonly IMemoryCache _cache;
        private readonly DashboardNotifier _dashboard;

        public TicketController(IUnitOfWork unitOfWork, ILogger<TicketController> logger, IConfiguration configuration,
            IMemoryCache cache, DashboardNotifier dashboard)
        {
            this._unitOfWork = unitOfWork;
            this._logger = logger;
            _configuration = configuration;
            _cache = cache;
            _dashboard = dashboard;
        }

        [HttpPost("Validate")]
        [EndpointName("ValidateTicket")]
        [EndpointSummary("Validate a ticket and return result")]
        [EndpointDescription("Check if ticket is valid or not, and mark as used")]
        public async Task<ApiResponse<TicketValidationResult>> Validate(string code)
        {
            if (!IsUsableCode(code))
                return InvalidCode();

            string? clientIP = getClientIP();
            string? requestId = Request.Headers[RequestIdHeader].FirstOrDefault();

            // Without a request id there is nothing safe to deduplicate on.
            if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 64)
                return await ValidateOnceAsync(code, clientIP, null);

            // A device that did not get the answer (timeout, lost packet) retries with the same
            // request id. The retry must get the answer of the first attempt: the ticket was
            // already burned by it, so validating again would refuse a legitimate holder.
            // The task itself is cached so a retry that arrives while the first attempt is still
            // running waits for it instead of racing it.
            string cacheKey = $"validate|{clientIP}|{code}|{requestId}";
            var pending = _cache.GetOrCreate(cacheKey, entry =>
            {
                entry.Size = 1;
                entry.AbsoluteExpirationRelativeToNow = IdempotencyWindow;
                return ValidateOnceAsync(code, clientIP, requestId);
            })!;

            var response = await pending;
            if (!response.Success)
                _cache.Remove(cacheKey); // let the next retry run again after a failure
            return response;
        }

        private async Task<ApiResponse<TicketValidationResult>> ValidateOnceAsync(string code, string? clientIP, string? requestId)
        {
            var apiResponse = new ApiResponse<TicketValidationResult> { Success = true };

            // True to mark the ticket as used and prevent reuse; false for a read-only validation
            bool persist = _configuration.GetValue<bool>("Persist");

            try
            {
                // Persist=false is a dry run: nothing is burned in any system.
                var result = await _unitOfWork.Tickets.ValidateAsync(code, readOnly: !persist, deviceId: clientIP, requestId: requestId);

                if (result.Persist && persist)
                {
                    if (result.IsExternal)
                    {
                        // Ticketek / Quentro: burned by ValidateAsync; log the read (by code, with
                        // the sector for the stats) in the same transaction.
                        await _unitOfWork.Tickets.LogExternalAsync(code, clientIP, result.TicketStatus, result.TicketType, requestId);
                    }
                    else
                    {
                        // Old system ticket: mark as used and log
                        bool granted = await _unitOfWork.Tickets.UseAsync(code, clientIP, result);
                        if (!granted)
                        {
                            // Another device burned the ticket between the check and the update.
                            _logger.LogWarning("Ticket {TicketId} was used concurrently; entry refused at {Device}", result.TicketId, clientIP);
                            result.TicketStatus = TicketStatus.Used;
                            result.M1 = "INVALIDA";
                            result.M2 = "USADA";
                        }
                    }
                    _unitOfWork.Commit();
                }

                apiResponse.Result = result;

                // Notify dashboard (fire-and-forget, don't block validation response; skip duplicate replay toasts)
                if (!result.IsReplay)
                    _ = _dashboard.NotifyAsync(code, clientIP, result);
            }
            catch (Exception ex)
            {
                apiResponse.Success = false;
                apiResponse.Message = "Unexpected Exception";
                apiResponse.Result = null;
                _logger.LogError(ex, "Error validating ticket");
            }

            return apiResponse;
        }

        [HttpPost("Verify")]
        [EndpointName("VerifyTicket")]
        [EndpointSummary("Check ticket status and return result")]
        [EndpointDescription("Check if ticket is valid or not, readonly, doesn't change status")]
        public async Task<ApiResponse<TicketValidationResult>> Verify(string code)
        {
            if (!IsUsableCode(code))
                return InvalidCode();

            var apiResponse = new ApiResponse<TicketValidationResult> { Success = true };

            try
            {
                // Read-only in every system: nothing is burned or logged.
                apiResponse.Result = await _unitOfWork.Tickets.ValidateAsync(code, readOnly: true, deviceId: getClientIP());
            }
            catch (Exception ex)
            {
                apiResponse.Success = false;
                apiResponse.Message = "Unexpected Exception";
                _logger.LogError(ex, "Error validating ticket");
            }

            return apiResponse;
        }

        private static bool IsUsableCode(string? code) =>
            !string.IsNullOrWhiteSpace(code) && code.Length <= MaxCodeLength;

        private static ApiResponse<TicketValidationResult> InvalidCode() => new()
        {
            Success = true,
            Result = new TicketValidationResult
            {
                TicketStatus = TicketStatus.NotFound,
                M1 = "ENTRADA",
                M2 = "NO ENCONTRADA"
            }
        };
    }
}
