using DoDdns.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;

var probeRequested = args.Contains("--health-check", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--health-check").ToArray());
var healthPort = builder.Configuration.GetValue("HealthPort", 8080);
if (healthPort is < 1 or > 65535)
{
    throw new ArgumentOutOfRangeException("HealthPort", "HealthPort must be between 1 and 65535");
}

if (probeRequested)
{
    using var probe = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    try
    {
        using var response = await probe.GetAsync($"http://127.0.0.1:{healthPort}/health", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Console.WriteLine($"Health endpoint returned HTTP {(int)response.StatusCode}");
        await response.Content.LoadIntoBufferAsync(4096, timeout.Token);
        Console.WriteLine(await response.Content.ReadAsStringAsync(timeout.Token));
        return response.StatusCode == HttpStatusCode.OK ? 0 : 1;
    }
    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
    {
        Console.WriteLine($"Health endpoint unavailable: {ex.Message}");
        return 1;
    }
}

using HttpClient httpClient = new(new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(5)
});
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, healthPort));

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.AddSingleton(httpClient);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<HealthMonitor>();
builder.Services.AddHostedService<UpdaterService>();

await using var host = builder.Build();

host.MapGet("/health", (HealthMonitor healthMonitor) =>
{
    var snapshot = healthMonitor.GetSnapshot();
    return Results.Json(snapshot, statusCode: snapshot.Status == "healthy"
        ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
});

await host.RunAsync();
return 0;
