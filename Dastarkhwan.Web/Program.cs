using Dastarkhwan.Integration;
using Dastarkhwan.Web.Composition;
using Dastarkhwan.Web.Configuration;
using Dastarkhwan.Web.Deployment;
using Dastarkhwan.Web.Logging;

// Composition root (D-032): Program.cs is the readable sequence; the blocks live in
// Dastarkhwan.Web/Composition (ServiceComposition, StartupComposition, PipelineComposition).
// Order is load-bearing at every step — registrations, startup gates, middleware and
// endpoint mapping all run in exactly the order written here.
var builder = WebApplication.CreateBuilder(args);
// H-2: pin DI validation in Development (captive scoped-from-singleton
// and unresolvable registrations fail at Build, not on first request).
// Explicit rather than relying on host defaults; Production unchanged
// (validation cost/behaviour there is a deliberate non-change).
builder.Host.UseDefaultServiceProvider((context, options) =>
{
    if (context.HostingEnvironment.IsDevelopment())
    {
        options.ValidateScopes = true;
        options.ValidateOnBuild = true;
    }
});
// API-6 (D-066): a global 1 MB request-size ceiling for JSON endpoints.
// Upload routes that intentionally allow larger payloads (e.g. POST
// /media/upload) raise the per-request limit before reading the form.
// Catalog import is structured JSON rows only — the original spreadsheet
// is parsed in the browser and never uploaded.
// The QR validation route keeps its own tighter 4 KB bound.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1_048_576);
// Centralized configuration: environment allowlist, crown-jewel
// secret files, placeholder rejection, Development/seed/partial-
// integration guards. Standard precedence; no ${VAR} expansion.
builder.AddCentralizedConfiguration();

// OPS-02: Development gets the human-readable block console; Production
// keeps the JSON console formatter so log aggregation stays machine-friendly.
// Clearing providers here is scoped to Development and does not change levels.
if (builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddProvider(new DastarkhwanConsoleLoggerProvider(builder.Configuration));
}

var allowedOrigins = builder.AddWebPlatformServices();
builder.AddCoreKitModules();
builder.AddRateLimiting();
builder.AddHostInfrastructure();
builder.Services.AddProductPermissions();

var app = builder.Build();

await app.ValidateDatabaseAsync();
app.LogCorsConfigurationWarning(allowedOrigins);
await app.SeedInitialAdminAsync();
await app.Services.ReconcileTenantRolesAsync();

app.MapHealthEndpoints();
app.MapPublicRuntimeConfig();
app.UseCoreKitPipeline();
app.MapPlatformRoutes();
app.MapApplicationEndpoints();
// Deployment (Phase 2 Lane C): on-demand TLS ask for tenant custom
// domains — called by the reverse proxy container-to-container, never
// proxied from the public internet by the shipped Caddyfile.
app.MapTlsAsk();
app.MapDevelopmentEndpoints();

app.Run();
