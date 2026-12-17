using Carnavacs.Api.Controllers.Helpers;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Carnavacs.Api.Tests;

public class UnitTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void ApiKeyStore_maps_a_key_to_its_client_and_ignores_short_keys()
    {
        var store = new ApiKeyStore(Config(new()
        {
            ["ApiKeys:tango01"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            ["ApiKeys:dashboard"] = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            ["ApiKeys:placeholder"] = "[main api key]",
        }), NullLogger<ApiKeyStore>.Instance);

        Assert.Equal(2, store.Count);
        Assert.Equal("tango01", store.FindClient("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
        Assert.Equal("dashboard", store.FindClient("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"));
        Assert.Null(store.FindClient("[main api key]"));
        Assert.Null(store.FindClient("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")); // case sensitive
    }

    [Fact]
    public void StartupConfig_names_every_missing_setting()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => StartupConfig.Validate(Config(new()
        {
            ["Jwt:Key"] = "too-short",
            ["Membership:ValidationKey"] = "[placeholder]",
        })));

        Assert.Contains("ConnectionStrings:Carnaval", ex.Message);
        Assert.Contains("Jwt:Key", ex.Message);
        Assert.Contains("Jwt:Issuer", ex.Message);
        Assert.Contains("Membership:ValidationKey", ex.Message);
        Assert.DoesNotContain("QuentroApi", ex.Message); // Quentro is off unless enabled
    }

    [Fact]
    public void Connection_string_gets_turnstile_friendly_defaults_unless_set()
    {
        var tuned = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(DapperContext.Tune("Server=db;Database=Carnaval"));
        Assert.Equal(5, tuned.ConnectTimeout);
        Assert.Equal(Microsoft.Data.SqlClient.PoolBlockingPeriod.NeverBlock, tuned.PoolBlockingPeriod);

        var kept = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
            DapperContext.Tune("Server=db;Connect Timeout=9;Pool Blocking Period=AlwaysBlock"));
        Assert.Equal(9, kept.ConnectTimeout);
        Assert.Equal(Microsoft.Data.SqlClient.PoolBlockingPeriod.AlwaysBlock, kept.PoolBlockingPeriod);
    }

    [Fact]
    public void StartupConfig_checks_optional_integrations_only_when_enabled()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => StartupConfig.Validate(Config(new()
        {
            ["QuentroApi:Enabled"] = "true",
            ["TicketApi:Sync"] = "true",
            ["TicketApi:BaseUrl"] = "file:///etc/passwd",
        })));

        Assert.Contains("QuentroApi:Servers", ex.Message);
        Assert.Contains("TicketApi:BaseUrl", ex.Message);
        Assert.Contains("TicketApi:ApiKey", ex.Message);
    }

    [Theory]
    [InlineData("1032000000000000000001", TicketType.Master)]
    [InlineData("1034000000000000000001", TicketType.Comision)]
    [InlineData("1031000000000000000001", TicketType.Colaborador)]
    [InlineData("5037012422043300000000", TicketType.Ubicacion)]
    [InlineData("2000000000000000000000", TicketType.Desconocido)]
    public void Ticket_type_is_read_from_the_code_prefix(string code, TicketType expected)
    {
        var ticket = new Ticket { Code = code };
        Assert.Equal(expected, ticket.GetType());
    }

    [Fact]
    public void Only_master_colaborador_and_comision_tickets_are_reusable()
    {
        Assert.True(new Ticket { Code = "1032000000000000000001" }.Reusable());
        Assert.True(new Ticket { Code = "1031000000000000000001" }.Reusable());
        Assert.True(new Ticket { Code = "1034000000000000000001" }.Reusable());
        Assert.False(new Ticket { Code = "1001000000000000000001" }.Reusable());
        Assert.False(new Ticket { Code = "5037012422043300000000" }.Reusable());
    }

    [Theory]
    [InlineData(TicketStatuses.OK, true)]
    [InlineData(TicketStatuses.Used, true)]
    [InlineData(TicketStatuses.NotFound, false)]
    [InlineData(TicketStatuses.Voided, false)]
    [InlineData(TicketStatuses.Invalid, false)]
    public void Only_found_non_void_non_invalid_results_are_persisted(TicketStatuses status, bool persisted)
    {
        var result = new TicketValidationResult { TicketStatus = new TicketStatus(status) };
        Assert.Equal(persisted, result.Persist);
    }

    [Fact]
    public void UnitOfWork_opens_no_connection_until_a_repository_is_used()
    {
        // Port 1 on loopback refuses at once: opening a connection here would throw.
        var context = new DapperContext("Server=127.0.0.1,1;Database=x;User Id=x;Password=x;Connect Timeout=1;TrustServerCertificate=true");
        using var uow = new UnitOfWork(context);

        uow.Commit();   // nothing was used: no-op, no connection

        Assert.ThrowsAny<Exception>(() => uow.Events);
    }
}
