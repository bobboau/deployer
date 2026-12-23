using Deployer.Core;
using Deployer.Data;
using Deployer.Server;
using Deployer.Server.Auth;
using Microsoft.AspNetCore.DataProtection;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers(options => options.Filters.Add<ApiExceptionFilter>());
builder.Services.AddDeployerDatabase(builder.Configuration);

// Credential secrets are encrypted with Data Protection. Keys are kept in the application database so any
// deployment works without shared disks. See docs/ARCHITECTURE.md ("Secrets") before going to production.
builder.Services.AddDataProtection()
    .SetApplicationName("Deployer")
    .PersistKeysToDbContext<DeployerDbContext>();

builder.Services.AddDeployerCore();
ApiAuthentication.AddApiAuthentication(builder.Services, builder.Configuration);
builder.Services.AddOpenApi();
builder.Services.AddProviderModules();

var app = builder.Build();

if (TokenCommand.Matches(args)) return await TokenCommand.RunAsync(app, args);

await app.MigrateDatabaseAsync();

if (app.Environment.IsDevelopment())
{
    app.UseWebAssemblyDebugging();
}

// Serves the Blazor WebAssembly client (its wwwroot and _framework files) as fingerprinted static assets.
app.MapStaticAssets();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapOpenApi("/api/openapi.json").RequireAuthorization();
app.Map("/api/{**rest}", () => Results.NotFound());
app.MapFallbackToFile("index.html");

app.Run();
return 0;
