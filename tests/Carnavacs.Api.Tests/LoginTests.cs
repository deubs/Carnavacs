using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Carnavacs.Api.Infrastructure;

namespace Carnavacs.Api.Tests;

public class LoginTests
{
    private static Task<HttpResponseMessage> Login(HttpClient client, string username, string password) =>
        client.PostAsJsonAsync("/Auth", new { username, password });

    [Fact]
    public async Task Correct_password_with_allowed_role_logs_in()
    {
        using var factory = new ApiFactory();
        factory.AddUser(1, "operator", "s3cret-pass", ["Otro", ApiFactory.AllowedRole]);

        var response = await Login(factory.CreateClient(), "operator", "s3cret-pass");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("success").GetBoolean());
        var user = body.GetProperty("result").GetProperty("user");
        Assert.Equal("operator", user.GetProperty("userName").GetString());
        Assert.False(user.TryGetProperty("password", out _));
        Assert.Equal(1, factory.UnitOfWork.UsersFake.SuccessfulLogins);
    }

    [Fact]
    public async Task Wrong_password_is_rejected_and_counted()
    {
        using var factory = new ApiFactory();
        factory.AddUser(1, "operator", "s3cret-pass", [ApiFactory.AllowedRole]);

        var response = await Login(factory.CreateClient(), "operator", "wrong");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(1, factory.UnitOfWork.UsersFake.FailedLogins);
        Assert.Equal(1, factory.UnitOfWork.Commits);
    }

    [Theory]
    [InlineData(false, false, false)] // not approved
    [InlineData(true, true, false)]   // locked out by an administrator
    [InlineData(true, false, true)]   // deleted
    public async Task Inactive_account_is_rejected_even_with_the_right_password(bool approved, bool lockedOut, bool deleted)
    {
        using var factory = new ApiFactory();
        factory.AddUser(1, "operator", "s3cret-pass", [ApiFactory.AllowedRole], approved, lockedOut, deleted);

        var response = await Login(factory.CreateClient(), "operator", "s3cret-pass");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData()]
    [InlineData("Cliente")]
    public async Task Account_without_an_allowed_role_is_rejected(params string[] roles)
    {
        using var factory = new ApiFactory();
        factory.AddUser(1, "buyer", "s3cret-pass", roles);

        var response = await Login(factory.CreateClient(), "buyer", "s3cret-pass");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Every_rejection_gives_the_same_message()
    {
        using var factory = new ApiFactory();
        factory.AddUser(1, "operator", "s3cret-pass", [ApiFactory.AllowedRole]);
        factory.AddUser(2, "buyer", "s3cret-pass", ["Cliente"]);
        var client = factory.CreateClient();

        var messages = new List<string?>();
        foreach (var (user, pass) in new[] { ("operator", "wrong"), ("nobody", "x"), ("buyer", "s3cret-pass") })
        {
            var body = await (await Login(client, user, pass)).Content.ReadFromJsonAsync<JsonElement>();
            messages.Add(body.GetProperty("message").GetString());
        }

        Assert.Single(messages.Distinct());
    }

    [Fact]
    public async Task Account_locks_after_too_many_failures_and_then_refuses_the_right_password()
    {
        using var factory = new ApiFactory();
        var user = factory.AddUser(1, "operator", "s3cret-pass", [ApiFactory.AllowedRole]);
        var client = factory.CreateClient();

        for (int i = 0; i < LoginManager.MaxFailedAttempts; i++)
            await Login(client, "operator", "wrong");

        var locked = await Login(client, "operator", "s3cret-pass");
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);

        // Once the window has passed the account works again.
        user.FailedPasswordAttemptWindowStart = DateTime.Now - LoginManager.LockoutWindow - TimeSpan.FromSeconds(1);
        var afterWindow = await Login(client, "operator", "s3cret-pass");
        Assert.Equal(HttpStatusCode.OK, afterWindow.StatusCode);
    }

    [Fact]
    public async Task Login_endpoint_is_rate_limited_per_client()
    {
        using var factory = new ApiFactory();
        var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (int i = 0; i < 15; i++)
            statuses.Add((await Login(client, "nobody", "x")).StatusCode);

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
    }

    [Fact]
    public async Task User_state_endpoint_reflects_a_revoked_account()
    {
        using var factory = new ApiFactory();
        var user = factory.AddUser(1, "operator", "s3cret-pass", [ApiFactory.AllowedRole]);
        var client = factory.CreateDeviceClient();

        var active = await client.GetFromJsonAsync<JsonElement>("/Auth/User?username=operator");
        Assert.True(active.GetProperty("success").GetBoolean());

        user.IsDelete = true;
        var revoked = await client.GetFromJsonAsync<JsonElement>("/Auth/User?username=operator");
        Assert.False(revoked.GetProperty("success").GetBoolean());
    }
}
