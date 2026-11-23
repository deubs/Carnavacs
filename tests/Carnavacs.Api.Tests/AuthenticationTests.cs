using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Carnavacs.Api.Tests;

public class AuthenticationTests
{
    [Theory]
    [InlineData("POST", "/Ticket/Validate?code=1234567890")]
    [InlineData("POST", "/Ticket/Verify?code=1234567890")]
    [InlineData("GET", "/Events/Current")]
    [InlineData("GET", "/Events/Stats")]
    [InlineData("GET", "/Events")]
    [InlineData("GET", "/Gates/Gates")]
    [InlineData("GET", "/Gates/Devices")]
    [InlineData("GET", "/Auth/User?username=someone")]
    public async Task Endpoint_without_credentials_is_rejected(string method, string url)
    {
        using var factory = new ApiFactory();
        var response = await factory.CreateClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, factory.UnitOfWork.TicketsFake.ValidateCalls);
    }

    [Theory]
    [InlineData("wrong-key-0123456789abcdef0123456789abcdef")]
    [InlineData("short")] // configured, but below the minimum length, so it is not loaded
    [InlineData("")]
    public async Task Wrong_api_key_is_rejected(string key)
    {
        using var factory = new ApiFactory();
        var request = new HttpRequestMessage(HttpMethod.Post, "/Ticket/Validate?code=1234567890");
        request.Headers.TryAddWithoutValidation("X-API-Key", key);
        var response = await factory.CreateClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Valid_api_key_reaches_ticket_validation()
    {
        using var factory = new ApiFactory();
        factory.UnitOfWork.TicketsFake.Enabled.Add("1234567890");
        var response = await factory.CreateDeviceClient().PostAsync("/Ticket/Validate?code=1234567890", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("result").GetProperty("isValid").GetBoolean());
    }

    [Fact]
    public async Task Jwt_from_login_opens_read_endpoints_but_not_ticket_validation()
    {
        using var factory = new ApiFactory();
        factory.AddUser(1, "operator", "s3cret-pass", [ApiFactory.AllowedRole]);
        var client = factory.CreateClient();

        var login = await client.PostAsJsonAsync("/Auth", new { username = "operator", password = "s3cret-pass" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Events/Current")).StatusCode);
        // Burning tickets is for devices only: the endpoint answers 401 to a caller without an API key.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/Ticket/Validate?code=1234567890", null)).StatusCode);
    }

    [Fact]
    public async Task Health_is_public_but_hides_details_without_api_key()
    {
        using var factory = new ApiFactory();

        var anonymous = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/Health");
        var result = anonymous.GetProperty("result");
        Assert.Equal(JsonValueKind.Null, result.GetProperty("system").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("database").ValueKind);

        var authenticated = await factory.CreateDeviceClient().GetFromJsonAsync<JsonElement>("/api/Health");
        Assert.Equal(JsonValueKind.Object, authenticated.GetProperty("result").GetProperty("system").ValueKind);
    }

    [Theory]
    [InlineData("/swagger")]
    [InlineData("/swagger/v1/swagger.json")]
    [InlineData("/openapi/v1.json")]
    [InlineData("/scalar/v1")]
    public async Task Api_documentation_is_not_served_in_production(string url)
    {
        using var factory = new ApiFactory();
        var response = await factory.CreateDeviceClient().GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Removed_demo_and_write_endpoints_are_gone()
    {
        using var factory = new ApiFactory();
        var client = factory.CreateDeviceClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/NFC")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.DeleteAsync("/Events?id=1")).StatusCode);
    }
}
