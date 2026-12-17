using Carnavacs.Api.Domain.Entities;

namespace Carnavacs.Api.Infrastructure.Interfaces
{
    public interface IEventRepository : IRepository<Event>
    {
        /// <summary>Next enabled event that has not finished, or null off-season.</summary>
        Task<Event?> GetCurrentAsync();
        Task<EventStats> GetStatsAsync(int? eventId);

        Task<List<Sector>> GetBySectorAsync(int? eventId);
    }
}
