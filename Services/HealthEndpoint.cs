using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DoDdns.Services;

internal static class HealthEndpoint
{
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
