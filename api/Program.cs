using Carnavacs.Api.Controllers.Helpers;
using Carnavacs.Api.Infrastructure;
using Carnavacs.Api.Infrastructure.Interfaces;
using Carnavacs.Api.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;
using Serilog;
using System.Text;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, configuration) =>
    configuration.ReadFrom.Configuration(context.Configuration));

// Fail at startup, with a readable message, instead of failing on the first request.
StartupConfig.Validate(builder.Configuration);

var sqlConn = builder.Configuration.GetConnectionString("Carnaval")!;
builder.Services.AddSingleton<DapperContext>(new DapperContext(sqlConn));
builder.Services.AddSingleton<Carnavacs.Api.Infrastructure.TokenHandler>();
builder.Services.AddSingleton<ApiKeyStore>();
builder.Services.AddMemoryCache(options => options.SizeLimit = 10_000);

builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
builder.Services.AddScoped<LoginManager>();

var ticketSources = TicketSources.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(ticketSources);

// Quentro boxes (2026 season) are only consulted when QuentroApi:Enabled is true. They are
// called while a DB transaction is open and a turnstile is waiting (device timeout is 3 s),
// so the call must give up quickly.
if (ticketSources.QuentroEnabled)
{
    var quentroTimeout = builder.Configuration.GetValue<double?>("QuentroApi:TimeoutSeconds") ?? 2;
    builder.Services.AddHttpClient<IQuentroApiClient, QuentroApiClient>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(quentroTimeout);
    });
}

// Ticketek integration API: tickets are pulled in the background into TicketekTickets, so a
// slow Ticketek never delays a turnstile.
builder.Services.AddHttpClient<TicketekClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(builder.Configuration.GetValue<double?>("TicketApi:TimeoutSeconds") ?? 20);
});
builder.Services.AddSingleton<TicketekSyncState>();
builder.Services.AddHttpClient(DashboardNotifier.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(2);
});
builder.Services.AddSingleton<DashboardNotifier>();
builder.Services.AddHttpClient();

builder.Services.AddControllers();

//CORS-----------------------------
var specificOrgins = "AppOrigins";
var corsOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];

builder.Services.AddCors(options =>
{
    options.AddPolicy(name: specificOrgins,
                      policy =>
                      {
                          policy.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod();
                      });
});

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            // TokenHandler issues tokens with audience = issuer
            ValidAudience = builder.Configuration["Jwt:Issuer"],
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]!)),
            ClockSkew = TimeSpan.FromMinutes(1)
        };
    })
    .AddApiKeyAuthentication();

builder.Services.AddAuthorization(options =>
{
    // Devices and the dashboard server: X-API-Key only.
    options.AddPolicy("RequireApiKey", policy =>
    {
        policy.AuthenticationSchemes.Add(ApiKeyDefaults.Scheme);
        policy.RequireAuthenticatedUser();
    });
    options.AddPolicy("RequireJwt", policy =>
    {
        policy.AuthenticationSchemes.Add(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
    });

    // Everything without an explicit attribute needs an API key or a JWT.
    // Anonymous endpoints must say so with [AllowAnonymous].
    var authenticated = new AuthorizationPolicyBuilder(ApiKeyDefaults.Scheme, JwtBearerDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .Build();
    options.DefaultPolicy = authenticated;
    options.FallbackPolicy = authenticated;
});

// Brute-force protection for /Auth, per client address.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

// API documentation is only generated and served in Development.
if (builder.Environment.IsDevelopment())
{
    // Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
    builder.Services.AddOpenApi(options =>
    {
        options.AddDocumentTransformer<BearerSecuritySchemeTransformer>();
    });
}

builder.Services.AddHostedService<TicketekSyncService>();

var app = builder.Build();

if (!app.Configuration.GetValue<bool>("Persist"))
    app.Logger.LogWarning("Persist is false: DRY RUN, tickets are validated but never burned or logged");
app.Logger.LogInformation("Ticket sources: legacy tables, Ticketek {Ticketek}, Quentro {Quentro}",
    ticketSources.TicketekEnabled ? "on" : "off", ticketSources.QuentroEnabled ? "on" : "off");

app.UseSerilogRequestLogging();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
    app.MapScalarApiReference().AllowAnonymous();
}

app.UseCors(specificOrgins);
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.Run();

public partial class Program { }
