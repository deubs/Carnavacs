using Carnavacs.Api.Controllers.Helpers;
using Carnavacs.Api.Domain;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure.Interfaces;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel;

namespace Carnavacs.Api.Controllers
{

    public class EventsController : BaseApiController
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly ILogger<EventsController> _logger;

        public EventsController(IUnitOfWork unitOfWork, ILogger<EventsController> logger)
        {
            this._unitOfWork = unitOfWork;
            this._logger = logger;
        }


        [EndpointName("GetEvents")]
        [EndpointSummary("Get All Events")]
        [EndpointDescription("Get All Enabled event for current edition")]
        [HttpGet]
        public async Task<ApiResponse<List<Event>>> GetAll()
        {
            var apiResponse = new ApiResponse<List<Event>>();

            try
            {
                var data = await _unitOfWork.Events.GetAllAsync();
                apiResponse.Success = true;
                apiResponse.Result = data.ToList();
            }
            catch (Exception ex)
            {
                apiResponse.Success = false;
                apiResponse.Message = "Unexpected error";
                _logger.LogError(ex, "Error getting all events");
            }

            return apiResponse;
        }

        [HttpGet("Current")]
        [EndpointName("GetCurrentEvent")]
        [EndpointSummary("Get Current Event")]
        [EndpointDescription("Get next available event")]

        [ProducesResponseType<ApiResponse<Event>>(StatusCodes.Status200OK, "application/json")]
        public async Task<ApiResponse<Event>> GetCurrent()
        {
            var apiResponse = new ApiResponse<Event>();

            try
            {
                var data = await _unitOfWork.Events.GetCurrentAsync();
                apiResponse.Success = true;
                apiResponse.Result = data;
            }
            catch (Exception ex)
            {
                apiResponse.Success = false;
                apiResponse.Message = "Unexpected error";
                _logger.LogError(ex, "Error getting all events");
            }

            return apiResponse;
        }


        [HttpGet("Stats")]
        [EndpointName("GetEventStats")]
        [EndpointSummary("Get Stats for current Event")]
        [EndpointDescription("Get information about the event.")]

        [ProducesResponseType<ApiResponse<Event>>(StatusCodes.Status200OK, "application/json")]
        public async Task<ApiResponse<EventStats>> GetStats(int? eventId)
        {
            var apiResponse = new ApiResponse<EventStats>();

            try
            {
                var data = await _unitOfWork.Events.GetStatsAsync(eventId);
                apiResponse.Success = true;
                apiResponse.Result = data;
            }
            catch (Exception ex)
            {
                apiResponse.Success = false;
                apiResponse.Message = "Unexpected error";
                _logger.LogError(ex, "Error getting event stats");
            }

            return apiResponse;
        }

        [HttpGet("SectorStats")]
        [EndpointName("GetEventStatsBySector")]
        [EndpointSummary("Get Stats for current Event. Detail by sector")]
        [EndpointDescription("Get detailed information about the event.")]

        [ProducesResponseType<ApiResponse<List<Sector>>>(StatusCodes.Status200OK, "application/json")]
        public async Task<ApiResponse<List<Sector>>> GetStatsBySector(int? eventId)
        {
            var apiResponse = new ApiResponse<List<Sector>>();

            try
            {
                var data = await _unitOfWork.Events.GetBySectorAsync(eventId);
                apiResponse.Success = true;
                apiResponse.Result = data;
            }
            catch (Exception ex)
            {
                apiResponse.Success = false;
                apiResponse.Message = "Unexpected error";
                _logger.LogError(ex, "Error getting event stats");
            }

            return apiResponse;
        }


        [HttpGet("{id}")]
        [ApiExplorerSettings(IgnoreApi = true)]
        public async Task<ApiResponse<Event>> GetById([Description("Auto generated id")] int id)
        {

            var apiResponse = new ApiResponse<Event>();

            try
            {
                var data = await _unitOfWork.Events.GetByIdAsync(id);
                apiResponse.Success = true;
                apiResponse.Result = data;
            }
            catch (Exception ex)
            {
                apiResponse.Success = false;
                apiResponse.Message = "Unexpected error";
                _logger.LogError(ex, "Error getting event by id");
            }

            return apiResponse;
        }

    }
}
