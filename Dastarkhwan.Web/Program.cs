using Dastarkhwan.Integration;
using Dastarkhwan.Web.Composition;
using Dastarkhwan.Web.Configuration;

// Composition root (D-032): Program.cs is the readable sequence; the blocks live in
// Dastarkhwan.Web/Composition (ServiceComposition, StartupComposition, PipelineComposition).
// Order is load-bearing at every step — registrations, startup gates, middleware and
// endpoint mapping all run in exactly the order written here.
var builder = WebApplication.CreateBuilder(args);
// API-6 (D-066): a global request-size ceiling for the whole host. No upload
// endpoints exist today (subscription proof upload is a recorded owner
// deferral that will set its own route limit when built), and the largest
// legitimate JSON bodies are far below this — 1 MB is proportionate headroom,
// not a constraint any real client can feel. The QR validation route keeps
// its own tighter 4 KB bound.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1_048_576);
builder.Configuration.AddEnvironmentVariableExpansion();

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
app.UseCoreKitPipeline();
app.MapPlatformRoutes();
app.MapApplicationEndpoints();
app.MapDevelopmentEndpoints();

app.Run();
