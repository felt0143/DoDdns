using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using System.Net;

namespace DoDdns.Services;

internal static class HealthEndpoint
{
    public static void ConfigureBinding(WebApplicationBuilder builder, int healthPort)
    {
        builder.WebHost.PreferHostingUrls(false);
        builder.WebHost.ConfigureKestrel(options =>
        {
            // Replace the default loader so configured endpoints cannot add listeners or reload them later.
            options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            options.Listen(IPAddress.Loopback, healthPort);
        });
    }

    public static void Map(WebApplication host)
    {
        host.MapGet("/health", (HealthMonitor healthMonitor) =>
        {
            var snapshot = healthMonitor.GetSnapshot();
            return Results.Json(snapshot, statusCode: snapshot.Status == "healthy"
                ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        });
    }
}
