using System.Text.Json;
using System.Text.Json.Serialization;
using Ledger.Api;
using Ledger.Api.Auth;
using Ledger.Api.Endpoints;
using Ledger.Application;
using Ledger.Application.Transfers;
using Ledger.Infrastructure;
using Ledger.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, logger) => logger
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console(new RenderedCompactJsonFormatter()));

var connectionString = builder.Configuration.GetConnectionString("Ledger")
                       ?? throw new InvalidOperationException("ConnectionStrings:Ledger is not set.");
var jwt = builder.Configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
var ledger = builder.Configuration.GetSection("Ledger").Get<LedgerOptions>() ?? new LedgerOptions();

builder.Services.AddSingleton(jwt);
builder.Services.AddSingleton(ledger);
builder.Services.AddSingleton(new TransferOptions { MaxAttempts = ledger.MaxAttempts });
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TokenIssuer>();
builder.Services.AddSingleton<TellerSeeder>();
builder.Services.AddLedgerApplication();
builder.Services.AddLedgerInfrastructure(connectionString);

builder.Services
    .AddIdentityCore<IdentityUser>(o =>
    {
        o.User.RequireUniqueEmail = true;
        o.Password.RequiredLength = 10;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<LedgerDbContext>();

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false; // keep "sub" and "role" as they are in the token
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = jwt.Key(),
            NameClaimType = "sub",
            RoleClaimType = "role",
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    });
builder.Services.AddAuthorizationBuilder().AddPolicy(Roles.Teller, p => p.RequireRole(Roles.Teller));

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<LedgerExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddDbContextCheck<LedgerDbContext>("sqlserver", tags: ["ready"]);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.Converters.Add(new UtcDateTimeConverter());
    o.SerializerOptions.Converters.Add(new PlainDecimalConverter());
});

var telemetry = builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("wallet-ledger"))
    .WithMetrics(m => m.AddAspNetCoreInstrumentation().AddMeter(LedgerMetrics.MeterName).AddPrometheusExporter());
if (!string.IsNullOrEmpty(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
    telemetry.WithTracing(t => t.AddAspNetCoreInstrumentation().AddOtlpExporter());

var app = builder.Build();

// `dotnet Ledger.Api.dll --migrate` applies migrations and exits: a compose one-shot service or a Kubernetes Job.
if (args.Contains("--migrate"))
{
    await using var db = await app.Services.GetRequiredService<IDbContextFactory<LedgerDbContext>>().CreateDbContextAsync();
    await db.Database.MigrateAsync();
    await app.Services.GetRequiredService<TellerSeeder>().RunAsync();
    Log.Information("Migrations applied");
    return;
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

app.MapOpenApi();
app.MapScalarApiReference();
app.MapGet("/", () => Results.Redirect("/scalar")).ExcludeFromDescription();
app.MapHealthChecks("/healthz", new() { Predicate = _ => false });
app.MapHealthChecks("/readyz", new() { Predicate = c => c.Tags.Contains("ready") });
app.MapPrometheusScrapingEndpoint("/metrics");
app.MapAuth();
app.MapLedger();

app.Run();

/// <summary>SQL Server datetime2 carries no offset; everything is stored in UTC, so say so on the wire.</summary>
internal sealed class UtcDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetDateTime().ToUniversalTime();

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}

/// <summary>
/// A decimal remembers its scale, so the same amount would print as 30 fresh from the request and
/// 30.0000 read back from a decimal(19,4) column. Always write the shortest form.
/// </summary>
internal sealed class PlainDecimalConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetDecimal();

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value / 1.0000000000000000000000000000m);
}

public partial class Program;
