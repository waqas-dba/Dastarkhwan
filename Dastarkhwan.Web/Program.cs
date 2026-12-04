using Dastarkhwan.Integration;
using Dastarkhwan.Web.Composition;
using Dastarkhwan.Web.Configuration;

// Composition root (D-032): Program.cs is the readable sequence; the blocks live in
// Dastarkhwan.Web/Composition (ServiceComposition, StartupComposition, PipelineComposition).
// Order is load-bearing at every step — registrations, startup gates, middleware and
// endpoint mapping all run in exactly the order written here.
var builder = WebApplication.CreateBuilder(args);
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
