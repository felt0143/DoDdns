using DoDdns.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace DoDdns.Tests;

public sealed class HealthEndpointTests
{
    [Fact]
    public async Task HealthEndpointAndProbe_ReportHealthStates()
    {
        var clock = new ManualTimeProvider();
        var monitor = new HealthMonitor(clock);
        var builder = WebApplication.CreateSlimBuilder();
        HealthEndpoint.ConfigureBinding(builder, 0);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(monitor);
        await using var host = builder.Build();
        HealthEndpoint.Map(host);

        using var timeout = CreateTimeout();
        await host.StartAsync(timeout.Token);
        var address = new Uri(Assert.Single(host.Urls));
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = address };

        await AssertHealthAsync(client, address.Port, HttpStatusCode.ServiceUnavailable,
            new HealthSnapshot("starting", null, null, 0), timeout.Token);

        monitor.RecordSuccess(TimeSpan.FromMinutes(15));
        var lastSuccess = clock.GetUtcNow();
        await AssertHealthAsync(client, address.Port, HttpStatusCode.OK,
            new HealthSnapshot("healthy", lastSuccess, lastSuccess, 0), timeout.Token);

        var elapsed = Task.Delay(TimeSpan.FromMinutes(21), clock, timeout.Token);
        var delay = await clock.WaitForDelayAsync(timeout.Token);
        delay.Elapse();
        await elapsed;
        await AssertHealthAsync(client, address.Port, HttpStatusCode.ServiceUnavailable,
            new HealthSnapshot("stale", lastSuccess, lastSuccess, 0), timeout.Token);

        monitor.RecordFailure();
        await AssertHealthAsync(client, address.Port, HttpStatusCode.ServiceUnavailable,
            new HealthSnapshot("unhealthy", clock.GetUtcNow(), lastSuccess, 1), timeout.Token);

        monitor.RecordSuccess(TimeSpan.FromMinutes(15));
        var recovery = clock.GetUtcNow();
        await AssertHealthAsync(client, address.Port, HttpStatusCode.OK,
            new HealthSnapshot("healthy", recovery, recovery, 0), timeout.Token);
    }

    [Theory]
    [InlineData("--Kestrel:Endpoints:External:Url=http://0.0.0.0:0")]
    [InlineData("--urls=http://0.0.0.0:0", "--preferHostingUrls=true")]
    [InlineData("--http_ports=8081", "--preferHostingUrls=true")]
    public async Task HealthEndpointBinding_IgnoresConfiguredExternalListeners(params string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        HealthEndpoint.ConfigureBinding(builder, 0);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new HealthMonitor(TimeProvider.System));
        await using var host = builder.Build();
        HealthEndpoint.Map(host);

        using var timeout = CreateTimeout();
        await host.StartAsync(timeout.Token);

        var address = new Uri(Assert.Single(host.Urls));
        Assert.Equal(Uri.UriSchemeHttp, address.Scheme);
        Assert.Equal(IPAddress.Loopback.ToString(), address.Host);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = address };
        using var response = await client.GetAsync("/health", timeout.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task HealthProbe_ReturnsFailureWhenEndpointIsUnreachable()
    {
        // Reserve a port without listening so no other server can answer the probe.
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        using var timeout = CreateTimeout();

        var probe = await RunProbeAsync(port, timeout.Token);

        Assert.Equal(1, probe.ExitCode);
        Assert.Contains("Health endpoint unavailable:", probe.Output);
    }

    private static async Task AssertHealthAsync(HttpClient client, int port, HttpStatusCode statusCode,
        HealthSnapshot expected, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync("/health", cancellationToken);
        Assert.Equal(statusCode, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(body);
        var json = document.RootElement;
        Assert.Equal(expected.Status, json.GetProperty("status").GetString());
        Assert.Equal(expected.LastCheckUtc, json.GetProperty("lastCheckUtc").Deserialize<DateTimeOffset?>());
        Assert.Equal(expected.LastSuccessfulCheckUtc, json.GetProperty("lastSuccessfulCheckUtc").Deserialize<DateTimeOffset?>());
        Assert.Equal(expected.ConsecutiveFailures, json.GetProperty("consecutiveFailures").GetInt32());

        var probe = await RunProbeAsync(port, cancellationToken);
        Assert.Equal(statusCode == HttpStatusCode.OK ? 0 : 1, probe.ExitCode);
        Assert.Contains($"Health endpoint returned HTTP {(int)statusCode}", probe.Output);
        Assert.Contains(body, probe.Output);
    }

    private static async Task<(int ExitCode, string Output)> RunProbeAsync(int port, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(typeof(HealthMonitor).Assembly.Location);
        startInfo.ArgumentList.Add("--health-check");
        startInfo.ArgumentList.Add($"--HealthPort={port}");

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start health probe");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return (process.ExitCode, await output + await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static CancellationTokenSource CreateTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return timeout;
    }
}
