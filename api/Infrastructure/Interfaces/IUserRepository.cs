using Carnavacs.Api.Domain.Entities;

namespace Carnavacs.Api.Infrastructure.Interfaces
{
    public interface IUserRepository : IRepository<User>
    {
        Task<User?> GetByUsernameAsync(string username);
        Task<IEnumerable<string>> GetRolesByUserIdAsync(int userId);

        /// <summary>Counts a failed password attempt inside the lockout window.</summary>
        Task RegisterFailedLoginAsync(int userId, DateTime now, TimeSpan window);

        /// <summary>Clears the failed-attempt counter and stamps the login date.</summary>
        Task RegisterSuccessfulLoginAsync(int userId, DateTime now);
    }
}
