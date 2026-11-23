using System.Net.Http.Json;
using System.Text.Json;

namespace Carnavacs.Api.Tests;

public class TicketValidationTests
{
    private const string Code = "1001000000000000000001";

    private static async Task<JsonElement> Validate(HttpClient client, string code, string? requestId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/Ticket/Validate?code={code}");
        if (requestId != null)
            request.Headers.Add("X-Request-Id", requestId);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static bool IsValid(JsonElement body) => body.GetProperty("result").GetProperty("isValid").GetBoolean();

    [Fact]
    public async Task Ticket_is_granted_once_and_refused_on_a_second_scan()
    {
        using var factory = new ApiFactory();
        factory.UnitOfWork.TicketsFake.Enabled.Add(Code);
        var client = factory.CreateDeviceClient();

        Assert.True(IsValid(await Validate(client, Code, "scan-1")));
        // A new scan (new request id) of the same code is a second entry attempt.
        Assert.False(IsValid(await Validate(client, Code, "scan-2")));
    }

    [Fact]
    public async Task Retry_with_the_same_request_id_gets_the_first_answer()
    {
        using var factory = new ApiFactory();
        var tickets = factory.UnitOfWork.TicketsFake;
        tickets.Enabled.Add(Code);
        var client = factory.CreateDeviceClient();

        var first = await Validate(client, Code, "scan-1");
        var retry = await Validate(client, Code, "scan-1");

        Assert.True(IsValid(first));
        Assert.True(IsValid(retry));
        Assert.Equal(1, tickets.ValidateCalls);
        Assert.Equal(1, tickets.UseCalls);
    }

    [Fact]
    public async Task Retry_that_arrives_while_the_first_attempt_is_running_shares_its_result()
    {
        using var factory = new ApiFactory();
        var tickets = factory.UnitOfWork.TicketsFake;
        tickets.Enabled.Add(Code);
        tickets.ValidateDelay = TimeSpan.FromMilliseconds(300);
        var client = factory.CreateDeviceClient();

        var first = Validate(client, Code, "scan-1");
        await Task.Delay(50);
        var retry = Validate(client, Code, "scan-1");

        Assert.True(IsValid(await first));
        Assert.True(IsValid(await retry));
        Assert.Equal(1, tickets.UseCalls);
    }

    [Fact]
    public async Task Without_a_request_id_nothing_is_deduplicated()
    {
        using var factory = new ApiFactory();
        factory.UnitOfWork.TicketsFake.Enabled.Add(Code);
        var client = factory.CreateDeviceClient();

        Assert.True(IsValid(await Validate(client, Code)));
        Assert.False(IsValid(await Validate(client, Code)));
    }

    [Fact]
    public async Task Losing_the_burn_race_turns_the_grant_into_a_refusal()
    {
        using var factory = new ApiFactory();
        var tickets = factory.UnitOfWork.TicketsFake;
        tickets.Enabled.Add(Code);
        tickets.LoseRaceOnUse = true;

        var body = await Validate(factory.CreateDeviceClient(), Code, "scan-1");

        Assert.False(IsValid(body));
        Assert.Equal("Used", body.GetProperty("result").GetProperty("ticketStatus").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Failure_hides_the_exception_text_and_is_not_cached()
    {
        using var factory = new ApiFactory();
        var tickets = factory.UnitOfWork.TicketsFake;
        tickets.Enabled.Add(Code);
        tickets.ThrowOnValidate = true;
        var client = factory.CreateDeviceClient();

        var failed = await Validate(client, Code, "scan-1");
        Assert.False(failed.GetProperty("success").GetBoolean());
        Assert.DoesNotContain("secret detail", failed.GetRawText());

        // The device retries the same scan once the backend is back: it must be evaluated again.
        tickets.ThrowOnValidate = false;
        Assert.True(IsValid(await Validate(client, Code, "scan-1")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("%20")]
    public async Task Blank_code_is_answered_as_not_found_without_touching_the_database(string code)
    {
        using var factory = new ApiFactory();
        var response = await factory.CreateDeviceClient().PostAsync($"/Ticket/Validate?code={code}", null);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(0, factory.UnitOfWork.TicketsFake.ValidateCalls);
        Assert.DoesNotContain("\"isValid\":true", text);
    }
}
