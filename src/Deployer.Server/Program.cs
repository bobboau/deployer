using Deployer.Core;
using Deployer.Data;
using Deployer.Server;
using Deployer.Server.Auth;
using Deployer.Server.Hosting;
using Microsoft.AspNetCore.DataProtection;

// A published server finds its settings and the client's files beside its binaries, whatever directory it
// is started from. In development (no wwwroot beside the binaries) the project folder is used, as usual.
var installFolder = AppContext.BaseDirectory;
var builder = WebApplication.CreateBuilder(Directory.Exists(Path.Combine(installFolder, "wwwroot"))
    ? new WebApplicationOptions { Args = args, ContentRootPath = installFolder }
    : new WebApplicationOptions { Args = args });

builder.Services.AddControllers(options => options.Filters.Add<ApiExceptionFilter>());
builder.Services.AddDeployerDatabase(builder.Configuration);

// Credential secrets are encrypted with Data Protection. With "Secrets:KeyDirectory" the keys live in that
// folder, apart from the ciphertext; without it they are kept in the application database, so local
// development needs no setup. See docs/ARCHITECTURE.md ("Secrets").
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("Deployer");
if (builder.Configuration["Secrets:KeyDirectory"] is { Length: > 0 } keyDirectory)
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
else
    dataProtection.PersistKeysToDbContext<DeployerDbContext>();

builder.Services.AddDeployerCore();
// "Files:Root" is the one folder operation steps may read and write files in (backups, for example).
// Without it: a "files" folder in the working directory.
builder.Services.Configure<Deployer.Core.Engine.FileAreaOptions>(builder.Configuration.GetSection("Files"));
ApiAuthentication.AddApiAuthentication(builder.Services, builder.Configuration);
builder.Services.AddOpenApi();
builder.Services.AddProviderModules();

var app = builder.Build();

if (AdminCommand.Matches(args)) return await AdminCommand.RunAsync(app, args);

await app.MigrateDatabaseAsync();

// "Hosting:PathBase" (for example /deployer) is the folder the application is served under when a reverse
// proxy gives it only part of a site. The proxy must pass the path on unchanged.
var pathBase = "/" + (app.Configuration["Hosting:PathBase"] ?? "").Trim().Trim('/');
if (pathBase != "/")
{
    app.UsePathBase(pathBase);
    app.UseRouting();
}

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
app.MapClientPage(pathBase);

app.Run();
return 0;
