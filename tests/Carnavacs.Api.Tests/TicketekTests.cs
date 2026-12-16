using System.Net.Http.Json;
using System.Text.Json;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Domain.Ticketek;
using Carnavacs.Api.Infrastructure.Services;

namespace Carnavacs.Api.Tests;

public class TicketekTests
{
    private const string Show = "CARNAVAL 2027 NOCHE 1";

    private static TicketekRow Row(int status = 1, string? show = Show, DateTime? usedAt = null, string? section = "PLATEA AF12") =>
        new() { Barcode = 123456789012, Showname = show, Status = status, UsedAt = usedAt, UsedDevice = "192.168.40.201", Section = section };

    [Theory]
    [InlineData("123456789012", true)]
    [InlineData("000000000000", false)]           // zero is not a barcode
    [InlineData("1234567890123456789", false)]    // 19 digits: does not fit a bigint safely
    [InlineData("12345A", false)]
    [InlineData("", false)]
    [InlineData("１２３", false)]                  // full-width digits are not ASCII digits
    public void Barcode_must_be_ascii_digits_that_fit_a_bigint(string code, bool ok)
    {
        Assert.Equal(ok, TicketekRules.TryParseBarcode(code, out _));
    }

    [Fact]
    public void Burned_now_is_the_only_grant_when_a_burn_was_attempted()
    {
        var granted = TicketekRules.Decide(Row(), Show, burnAttempted: true, burnedNow: true);
        Assert.True(granted.IsValid);
        Assert.True(granted.GrantedByStatus);
        Assert.Equal(TicketSource.Ticketek, granted.Source);
        Assert.Equal("PLATEA A", granted.TicketType);

        // The UPDATE matched nothing but the row looks usable: refuse, never open the gate.
        var notBurned = TicketekRules.Decide(Row(), Show, burnAttempted: true, burnedNow: false);
        Assert.False(notBurned.IsValid);
    }

    [Fact]
    public void Read_only_check_reports_an_unused_ticket_as_valid()
    {
        var result = TicketekRules.Decide(Row(), Show, burnAttempted: false, burnedNow: false);
        Assert.True(result.IsValid);
        Assert.False(result.GrantedByStatus);
    }

    [Fact]
    public void Used_ticket_shows_the_time_it_was_used()
    {
        var result = TicketekRules.Decide(Row(usedAt: new DateTime(2027, 2, 6, 21, 47, 0)), Show, true, false);
        Assert.Equal(TicketStatus.Used, result.TicketStatus);
        Assert.Equal("USADA-21:47", result.M2);
        Assert.Equal("192.168.40.201", result.Gate);
    }

    [Fact]
    public void Voided_ticket_is_refused_even_if_tonight()
    {
        var result = TicketekRules.Decide(Row(status: 3), Show, true, false);
        Assert.Equal(TicketStatus.Voided, result.TicketStatus);
        Assert.Equal("ANULADA", result.M2);
    }

    [Fact]
    public void Ticket_of_another_night_is_refused()
    {
        var result = TicketekRules.Decide(Row(show: "CARNAVAL 2027 NOCHE 2"), Show, true, false);
        Assert.Equal(TicketStatus.Invalid, result.TicketStatus);
        Assert.Equal("OTRA NOCHE", result.M2);
    }

    [Fact]
    public void Unknown_barcode_is_not_found()
    {
        var result = TicketekRules.Decide(null, Show, true, false);
        Assert.False(result.Exists);
    }

    [Theory]
    [InlineData("PLATEA AF12", "PLATEA A")]
    [InlineData("PREFERENCIAL F3", "PREFERENCIAL")]
    [InlineData("PALCO FAMILIAR F12", "PALCO FAMILIAR")]
    [InlineData("OFICIAL", "Popular")]
    [InlineData("POPULAR", "Popular")]
    [InlineData(null, "Popular")]
    [InlineData("F1", "Popular")] // an F in first position is not a row marker
    public void Sector_name_drops_the_row_suffix(string? section, string expected)
    {
        Assert.Equal(expected, TicketekRules.SectorName(section));
    }

    [Fact]
    public void Granted_ticketek_messages_fit_16_char_lcd_and_keep_sector()
    {
        var granted = TicketekRules.Decide(Row(section: "PLATEA AF12"), Show, burnAttempted: true, burnedNow: true);
        Assert.True(granted.M1!.Length <= 16);
        Assert.True(granted.M2!.Length <= 16);
        Assert.Contains("PLATEA A", granted.M2);
    }

    [Fact]
    public void Sync_url_escapes_values_and_uses_a_literal_slash_in_any_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            // de-DE uses '.' as date separator: an unquoted '/' would turn into '.'.
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var url = TicketekClient.BuildUrl("https://ticketek.example/api/v1/tickets", "NOCHE 1 & 2",
                new DateTime(2027, 1, 9, 23, 5, 0), "abc/def");
            Assert.Equal("https://ticketek.example/api/v1/tickets?showname=NOCHE%201%20%26%202" +
                         "&updatedAt_gte=2027%2F01%2F09%2023%3A05&_id_next=abc%2Fdef", url);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Sync_page_accepts_numbers_sent_as_strings()
    {
        const string json = """
            {"tickets":[{"_id":"65a1","barcode":"123456789012","status":"1","seat":"7","section":"POPULAR",
                         "showname":"N1","updatedAt":"2027-01-09T23:05:00Z","createdAt":"2027-01-09T23:00:00Z"}],
             "remainingTickets":0,"lastId":"65a1"}
            """;
        var page = JsonSerializer.Deserialize<Carnavacs.Api.Domain.Entities.Ticketek.ApiResponse>(json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(123456789012, page.Tickets[0].Barcode);
        Assert.Equal(7, page.Tickets[0].Seat);
    }

    [Fact]
    public void Sync_page_tolerates_null_and_empty_optional_fields()
    {
        const string json = """
            {"tickets":[{"_id":"65a2","barcode":"123456789013","status":1,"sequence":null,"seat":null,
                         "mjt":"","section":"POPULAR","showname":"N1","updatedAt":"","createdAt":null}],
             "remainingTickets":0,"lastId":"65a2"}
            """;
        var page = JsonSerializer.Deserialize<Carnavacs.Api.Domain.Entities.Ticketek.ApiResponse>(json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var t = Assert.Single(page.Tickets);
        Assert.Equal(123456789013, t.Barcode);
        Assert.Null(t.Sequence);
        Assert.Null(t.Seat);
        Assert.Null(t.Mjt);
        Assert.Null(t.UpdatedAt);
        Assert.Null(t.CreatedAt);
    }

    // --- through the HTTP pipeline, with the fake repository ---

    private static async Task<JsonElement> Post(HttpClient client, string path)
    {
        var response = await client.PostAsync(path, null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Granted_ticketek_entry_is_logged_by_code_with_its_sector_and_committed()
    {
        using var factory = new ApiFactory();
        var tickets = factory.UnitOfWork.TicketsFake;
        tickets.External["123456789012"] = TicketekRules.Decide(Row(), Show, true, true);
        var client = factory.CreateDeviceClient();

        var body = await Post(client, "/Ticket/Validate?code=123456789012");

        var result = body.GetProperty("result");
        Assert.True(result.GetProperty("isValid").GetBoolean());
        Assert.Equal("Ticketek", result.GetProperty("source").GetString());
        Assert.Equal(false, tickets.LastReadOnly);
        Assert.Equal(0, tickets.UseCalls); // legacy burn not involved
        var log = Assert.Single(tickets.ExternalLogs);
        Assert.Equal(("123456789012", TicketStatus.OK, "PLATEA A"), log);
        Assert.Equal(1, factory.UnitOfWork.Commits);
    }

    [Fact]
    public async Task Ticket_of_another_night_is_neither_logged_nor_committed()
    {
        using var factory = new ApiFactory();
        var tickets = factory.UnitOfWork.TicketsFake;
        tickets.External["123456789012"] = TicketekRules.Decide(Row(show: "OTRA"), Show, true, false);
        var client = factory.CreateDeviceClient();

        var body = await Post(client, "/Ticket/Validate?code=123456789012");

        Assert.False(body.GetProperty("result").GetProperty("isValid").GetBoolean());
        Assert.Empty(tickets.ExternalLogs);
        Assert.Equal(0, factory.UnitOfWork.Commits);
    }

    [Fact]
    public async Task Verify_is_read_only()
    {
        using var factory = new ApiFactory();
        var tickets = factory.UnitOfWork.TicketsFake;
        tickets.External["123456789012"] = TicketekRules.Decide(Row(), Show, false, false);
        var client = factory.CreateDeviceClient();

        await Post(client, "/Ticket/Verify?code=123456789012");

        Assert.Equal(true, tickets.LastReadOnly);
        Assert.Empty(tickets.ExternalLogs);
        Assert.Equal(0, factory.UnitOfWork.Commits);
    }

    [Fact]
    public async Task Probes_are_anonymous_and_liveness_never_needs_the_database()
    {
        using var factory = new ApiFactory();
        var client = factory.CreateClient();

        var live = await client.GetAsync("/api/Health/live");
        Assert.Equal(System.Net.HttpStatusCode.OK, live.StatusCode);

        // The test connection string points nowhere: not ready.
        var ready = await client.GetAsync("/api/Health/ready");
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, ready.StatusCode);
    }
}
