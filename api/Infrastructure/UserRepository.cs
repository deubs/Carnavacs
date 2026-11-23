using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure.Interfaces;
using Dapper;
using System.Data;

namespace Carnavacs.Api.Infrastructure
{
    internal class UserRepository : RepositoryBase, IUserRepository
    {
        public UserRepository(IDbTransaction transaction)
            : base(transaction)
        {
        }

        public async Task<User> GetByIdAsync(long id)
        {
            var result = await Connection.QuerySingleAsync<User>("SELECT * FROM [Usuarios] (NOLOCK) WHERE [Id] = @Id", new { Id = id }, Transaction);
            return result;
        }

        public Task<string> AddAsync(User entity)
        {
            throw new NotImplementedException();
        }

        public Task<string> UpdateAsync(User entity)
        {
            throw new NotImplementedException();
        }

        public Task<string> DeleteAsync(long id)
        {
            throw new NotImplementedException();
        }

        public async Task<User?> GetByUsernameAsync(string username)
        {
            var sql = @"SELECT [Id], [Username] AS UserName,
                               LTRIM(RTRIM(ISNULL([FirstName], '') + ' ' + ISNULL([LastName], ''))) AS Name,
                               [Email], [Password], [IsApproved], [IsLockedOut], [IsDelete],
                               [FailedPasswordAttemptCount], [FailedPasswordAttemptWindowStart]
                         FROM [Usuarios]
                         WHERE [Username] = @Username";
            // Usernames are not declared unique in the schema: never pick one of several rows.
            var rows = (await Connection.QueryAsync<User>(sql, new { Username = username }, Transaction)).ToList();
            return rows.Count == 1 ? rows[0] : null;
        }

        public async Task RegisterFailedLoginAsync(int userId, DateTime now, TimeSpan window)
        {
            // One statement: restart the window when it has expired, otherwise add one.
            var sql = @"UPDATE [Usuarios]
                        SET [FailedPasswordAttemptCount] =
                                CASE WHEN [FailedPasswordAttemptWindowStart] IS NULL
                                       OR [FailedPasswordAttemptWindowStart] < @windowStart
                                     THEN 1 ELSE ISNULL([FailedPasswordAttemptCount], 0) + 1 END,
                            [FailedPasswordAttemptWindowStart] =
                                CASE WHEN [FailedPasswordAttemptWindowStart] IS NULL
                                       OR [FailedPasswordAttemptWindowStart] < @windowStart
                                     THEN @now ELSE [FailedPasswordAttemptWindowStart] END
                        WHERE [Id] = @userId";
            await Connection.ExecuteAsync(sql, new { userId, now, windowStart = now - window }, Transaction);
        }

        public async Task RegisterSuccessfulLoginAsync(int userId, DateTime now)
        {
            var sql = @"UPDATE [Usuarios]
                        SET [FailedPasswordAttemptCount] = 0,
                            [FailedPasswordAttemptWindowStart] = NULL,
                            [LastLoginDate] = @now
                        WHERE [Id] = @userId";
            await Connection.ExecuteAsync(sql, new { userId, now }, Transaction);
        }

        public async Task<IEnumerable<string>> GetRolesByUserIdAsync(int userId)
        {
            var sql = @"SELECT r.[Nombre]
                         FROM [Usuarios_Roles] ur
                         JOIN [Roles] r ON ur.[RoleFk] = r.[Id]
                         WHERE ur.[UserFk] = @UserId";
            var result = await Connection.QueryAsync<string>(sql, new { UserId = userId }, Transaction);
            return result;
        }

        public Task<IReadOnlyList<User>> GetAllAsync()
        {
            throw new NotImplementedException();
        }
    }
}
