using System.Security.Cryptography;
using System.Text;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Carnavacs.Api.Tests;

/// <summary>
/// Hosts the real API pipeline with a fake unit of work. Settings are passed as environment
/// variables because Program.cs reads configuration before the test host can override it,
/// and because they must win over any local appsettings.json.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    public const string DeviceKey = "test-device-key-0123456789abcdef0123456789";
    public const string ValidationKey = "00112233445566778899AABBCCDDEEFF";
    public const string AllowedRole = "Operador";

    public FakeUnitOfWork UnitOfWork { get; } = new();

    static ApiFactory()
    {
        var settings = new Dictionary<string, string>
        {
            ["ConnectionStrings__Carnaval"] = "Server=127.0.0.1,1;Database=none;User Id=none;Password=none;Connect Timeout=1;TrustServerCertificate=true",
            ["Jwt__Key"] = "test-signing-key-0123456789abcdef0123456789",
            ["Jwt__Issuer"] = "carnavacs-tests",
            ["Membership__ValidationKey"] = ValidationKey,
            ["QuentroApi__Servers__0"] = "http://127.0.0.1:1",
            ["ApiKeys__turnstiles"] = DeviceKey,
            ["ApiKeys__tooshort"] = "short",
            ["Auth__AllowedRoles__0"] = AllowedRole,
            ["Persist"] = "true",
            ["TicketApi__Sync"] = "false",
            ["Dashboard__Url"] = "",
            ["Serilog__WriteTo__0__Name"] = "Console",
            ["Serilog__WriteTo__1__Name"] = "Console",
        };
        foreach (var (key, value) in settings)
            Environment.SetEnvironmentVariable(key, value);
        Environment.SetEnvironmentVariable("DASHBOARD_URL", null);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IUnitOfWork>();
            services.AddScoped<IUnitOfWork>(_ => UnitOfWork);
        });
    }

    public HttpClient CreateDeviceClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", DeviceKey);
        return client;
    }

    /// <summary>Legacy membership hash, the same format LoginManager checks.</summary>
    public static string HashPassword(string password)
    {
        using var hmac = new HMACSHA1(Convert.FromHexString(ValidationKey));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.Unicode.GetBytes(password)));
    }

    public User AddUser(int id, string username, string password, string[] roles,
        bool approved = true, bool lockedOut = false, bool deleted = false)
    {
        var user = new User
        {
            Id = id,
            UserName = username,
            Name = username,
            Email = $"{username}@example.com",
            Password = HashPassword(password),
            IsApproved = approved,
            IsLockedOut = lockedOut,
            IsDelete = deleted,
        };
        UnitOfWork.UsersFake.Users[username] = user;
        UnitOfWork.UsersFake.Roles[id] = roles;
        return user;
    }
}
