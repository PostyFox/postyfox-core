using Microsoft.EntityFrameworkCore;
using Neillans.Adapters.Secrets.Core;
using OpenTelemetry;
using OpenTelemetry.Logs;
using PostyFox.Api.Core.Endpoints;
using PostyFox.Application;
using PostyFox.Infrastructure;
using PostyFox.Infrastructure.Persistence;
using PostyFox.Infrastructure.Telemetry;
using PostyFox.Web.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddPostyFoxAuth(builder.Configuration);
builder.Services.AddPostyFoxTelemetry("postyfox-core-api");
// Enrich logs with PostId from Baggage (added here, not in shared Web, which can't ref Infrastructure).
builder.Services.AddOpenTelemetry().WithLogging(l => l.AddProcessor(new PostIdLogEnricher()));
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddPostyFoxRateLimiting();
builder.Services.AddHealthChecks();

var app = builder.Build();

if (builder.Configuration.GetValue<bool>("ApplyMigrations"))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

if (builder.Configuration.GetValue<bool>("SeedServiceDefinitions"))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await ServiceDefinitionSeeder.SeedAsync(db);
    await DiscordWebhookMover.MoveAsync(db, scope.ServiceProvider.GetRequiredService<ISecretsProvider>(), app.Logger);
}

app.UsePostyFoxForwardedHeaders();
app.UsePostyFoxLocalization();
app.MapOpenApi();
app.UseSwaggerUI(o =>
{
    o.SwaggerEndpoint("/openapi/v1.json", "PostyFox Core API");
    o.RoutePrefix = "swagger";
});
app.UsePostyFoxSecurityHeaders();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UsePostyFoxTermsOfService();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
app.MapGet("/readyz", async (AppDbContext db) =>
    await db.Database.CanConnectAsync() ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503)).AllowAnonymous();

// Version is baked into the image at build time (POSTYFOX_VERSION, from the Dockerfile VERSION arg);
// falls back to a dev marker for local runs. Anonymous so the frontend footer can show it.
var coreVersion = Environment.GetEnvironmentVariable("POSTYFOX_VERSION") ?? "0.0.0-dev";
app.MapGet("/api/version",
    () => Results.Ok(new { service = "postyfox-core-api", version = coreVersion })).AllowAnonymous();

app.MapProfileEndpoints();
app.MapTermsEndpoints();
app.MapAdminEndpoints();
app.MapServiceEndpoints();
app.MapTemplateEndpoints();
app.MapTagPresetEndpoints();
app.MapTextTemplateEndpoints();
app.MapSequenceEndpoints();
app.MapTriggerEndpoints();
app.MapMediaEndpoints();

app.Run();

/// <summary>Exposed for integration testing via WebApplicationFactory.</summary>
public partial class Program;
