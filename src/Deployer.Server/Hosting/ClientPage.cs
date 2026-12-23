using System.Net.Mime;

namespace Deployer.Server.Hosting;

/// <summary>
/// Serves the client's index.html for every address that is not a file or an API call, with its
/// &lt;base href&gt; pointing at the folder the application is hosted under ("/" or Hosting:PathBase). The
/// client uses only relative addresses, so that one element is all that has to change.
/// </summary>
public static class ClientPage
{
    private const string RootBase = "<base href=\"/\" />";

    public static void MapClientPage(this WebApplication app, string pathBase)
    {
        string? page = null;
        app.MapFallback("{*path:nonfile}", async context =>
        {
            if (page is null)
            {
                var file = app.Environment.WebRootFileProvider.GetFileInfo("index.html");
                if (!file.Exists) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
                await using var stream = file.CreateReadStream();
                using var reader = new StreamReader(stream);
                var html = await reader.ReadToEndAsync(context.RequestAborted);
                if (!html.Contains(RootBase))
                    throw new InvalidOperationException($"index.html has no {RootBase} element to point at {pathBase}/.");
                page = html.Replace(RootBase, $"<base href=\"{pathBase.TrimEnd('/')}/\" />");
            }

            context.Response.ContentType = MediaTypeNames.Text.Html + "; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            await context.Response.WriteAsync(page, context.RequestAborted);
        });
    }
}
