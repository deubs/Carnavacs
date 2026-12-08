using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure.Interfaces;

namespace Carnavacs.Api.Tests;

/// <summary>In-memory stand-ins for the repositories, so tests never need SQL Server.</summary>
public class FakeUnitOfWork : IUnitOfWork
{
    public FakeTicketRepository TicketsFake { get; } = new();
    public FakeUserRepository UsersFake { get; } = new();
    public FakeEventRepository EventsFake { get; } = new();
    public int Commits { get; private set; }

    public IEventRepository Events => EventsFake;
    public IGateRepository Gates => throw new NotSupportedException();
    public ITicketRepository Tickets => TicketsFake;
    public IUserRepository Users => UsersFake;

    public void Commit() => Commits++;
    public void Dispose() { }
}

public class FakeEventRepository : IEventRepository
{
    public Event? Current { get; set; }

    public Task<Event?> GetCurrentAsync() => Task.FromResult(Current);
    public Task<EventStats> GetStatsAsync(int? eventId) => Task.FromResult(new EventStats());
    public Task<List<Sector>> GetBySectorAsync(int? eventId) => Task.FromResult(new List<Sector>());
    public Task<IReadOnlyList<Event>> GetAllAsync() => Task.FromResult<IReadOnlyList<Event>>(new List<Event>());
    public Task<Event> GetByIdAsync(long id) => Task.FromResult(Current!);
    public Task<string> AddAsync(Event entity) => throw new NotImplementedException();
    public Task<string> UpdateAsync(Event entity) => throw new NotImplementedException();
    public Task<string> DeleteAsync(long id) => throw new NotImplementedException();
}

/// <summary>
/// Models single-use tickets: a code in <see cref="Enabled"/> is granted once and then reported used.
/// </summary>
public class FakeTicketRepository : ITicketRepository
{
    public HashSet<string> Enabled { get; } = new();
    public int ValidateCalls { get; private set; }
    public int UseCalls { get; private set; }
    public bool ThrowOnValidate { get; set; }
    public bool LoseRaceOnUse { get; set; }
    public TimeSpan ValidateDelay { get; set; } = TimeSpan.Zero;
    /// <summary>Codes answered as if found in Ticketek (or another external system).</summary>
    public Dictionary<string, TicketValidationResult> External { get; } = new();
    public bool? LastReadOnly { get; private set; }

    public async Task<TicketValidationResult> ValidateAsync(string code, bool readOnly = false, string? deviceId = null, string? requestId = null)
    {
        ValidateCalls++;
        if (ValidateDelay > TimeSpan.Zero)
            await Task.Delay(ValidateDelay);
        if (ThrowOnValidate)
            throw new InvalidOperationException("database is down (secret detail)");
        LastReadOnly = readOnly;

        if (External.TryGetValue(code, out var external))
            return external;
        if (Enabled.Contains(code))
            return new TicketValidationResult { TicketId = 1, TicketStatus = TicketStatus.OK, GrantedByStatus = true, M1 = "BIENVENIDO", M2 = "ADELANTE" };
        return new TicketValidationResult { TicketId = 1, TicketStatus = TicketStatus.Used, M1 = "INVALIDA", M2 = "USADA" };
    }

    public Task<bool> UseAsync(string code, string? device, TicketValidationResult validation)
    {
        UseCalls++;
        if (LoseRaceOnUse)
            return Task.FromResult(false);
        Enabled.Remove(code);
        return Task.FromResult(true);
    }

    public List<(string Code, TicketStatus Status, string? Type)> ExternalLogs { get; } = new();
    public Task LogExternalAsync(string code, string? device, TicketStatus status, string? ticketType = null, string? requestId = null)
    {
        ExternalLogs.Add((code, status, ticketType));
        return Task.CompletedTask;
    }
    public Task<DateTime?> GetLastSyncAsync(string showName) => Task.FromResult<DateTime?>(null);
    public Task<IReadOnlyList<Ticket>> GetAllAsync() => throw new NotImplementedException();
    public Task<Ticket> GetByIdAsync(long id) => throw new NotImplementedException();
    public Task<string> AddAsync(Ticket entity) => throw new NotImplementedException();
    public Task<string> UpdateAsync(Ticket entity) => throw new NotImplementedException();
    public Task<string> DeleteAsync(long id) => throw new NotImplementedException();
}

public class FakeUserRepository : IUserRepository
{
    public Dictionary<string, User> Users { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<int, string[]> Roles { get; } = new();
    public int FailedLogins { get; private set; }
    public int SuccessfulLogins { get; private set; }

    public Task<User?> GetByUsernameAsync(string username) =>
        Task.FromResult(Users.TryGetValue(username, out var u) ? u : null);

    public Task<IEnumerable<string>> GetRolesByUserIdAsync(int userId) =>
        Task.FromResult<IEnumerable<string>>(Roles.TryGetValue(userId, out var r) ? r : []);

    public Task RegisterFailedLoginAsync(int userId, DateTime now, TimeSpan window)
    {
        FailedLogins++;
        var user = Users.Values.First(u => u.Id == userId);
        bool expired = user.FailedPasswordAttemptWindowStart is not DateTime start || start < now - window;
        user.FailedPasswordAttemptCount = expired ? 1 : (user.FailedPasswordAttemptCount ?? 0) + 1;
        if (expired)
            user.FailedPasswordAttemptWindowStart = now;
        return Task.CompletedTask;
    }

    public Task RegisterSuccessfulLoginAsync(int userId, DateTime now)
    {
        SuccessfulLogins++;
        var user = Users.Values.First(u => u.Id == userId);
        user.FailedPasswordAttemptCount = 0;
        user.FailedPasswordAttemptWindowStart = null;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<User>> GetAllAsync() => throw new NotImplementedException();
    public Task<User> GetByIdAsync(long id) => throw new NotImplementedException();
    public Task<string> AddAsync(User entity) => throw new NotImplementedException();
    public Task<string> UpdateAsync(User entity) => throw new NotImplementedException();
    public Task<string> DeleteAsync(long id) => throw new NotImplementedException();
}
