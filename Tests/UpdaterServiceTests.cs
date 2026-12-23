using DoDdns.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace DoDdns.Tests;

public sealed class UpdaterServiceTests
{
    [Theory]
    [InlineData("TargetDomain", null)]
    [InlineData("TargetDomain", "https://example.com")]
    [InlineData("TargetHostName", null)]
    [InlineData("TargetHostName", "shop.other.com")]
    [InlineData("TargetHostName", "notexample.com")]
    [InlineData("DigitalOceanAccessToken", null)]
    [InlineData("DigitalOceanAccessToken", "Bearer token")]
    [InlineData("GetPublicIpUrl", null)]
    [InlineData("GetPublicIpUrl", "http://ip.example.com/")]
    [InlineData("UpdatePeriodMinutes", null)]
    [InlineData("UpdatePeriodMinutes", "0")]
    [InlineData("UpdatePeriodMinutes", "NaN")]
    [InlineData("UpdatePeriodMinutes", "Infinity")]
    [InlineData("UpdatePeriodMinutes", "0,5")]
    [InlineData("UpdatePeriodMinutes", "100000")]
    public void InvalidConfiguration_FailsBeforeAnyHttpRequest(string key, string? value)
    {
        using var handler = new StubHttpHandler();
        using var client = new HttpClient(handler);
        var configuration = CreateConfiguration(key, value);

        var exception = Assert.ThrowsAny<ArgumentException>(() =>
            new UpdaterService(client, NullLogger<UpdaterService>.Instance, configuration, new HealthMonitor(TimeProvider.System), TimeProvider.System));

        Assert.Equal(key, exception.ParamName);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("EXAMPLE.COM.", "@")]
    [InlineData("Shop.Example.Com.", "shop")]
    [InlineData("a.b.example.com", "a.b")]
    public async Task DifferentIp_UpdatesNormalizedTargetRecord(string hostname, string recordName)
    {
        using var handler = new StubHttpHandler(
            StubHttpHandler.Response("1.1.1.1"),
            StubHttpHandler.Response(UpdaterTests.Records($$"""{"id":42,"type":"A","name":"{{recordName}}","data":"8.8.8.8"}""")),
            StubHttpHandler.Response("{}"));
        using var client = new HttpClient(handler);
        var logger = new RecordingLogger();
        var healthMonitor = new HealthMonitor(TimeProvider.System);
        using var service = new UpdaterService(client, logger, CreateConfiguration("TargetHostName", hostname), healthMonitor, TimeProvider.System);
        using var timeout = CreateTimeout();

        await service.StartAsync(timeout.Token);
        try
        {
            await handler.WaitForRequestsAsync(3, timeout.Token);
            while (healthMonitor.GetSnapshot().Status == "starting")
            {
                await Task.Delay(10, timeout.Token);
            }
            Assert.Equal("healthy", healthMonitor.GetSnapshot().Status);
            var log = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
            Assert.Contains("Updated DNS A record", log.Message);
            Assert.Equal(recordName, log.Properties["RecordName"]);
            Assert.Equal("example.com", log.Properties["Domain"]);
            Assert.Equal(42, log.Properties["RecordId"]);
            Assert.Equal(IPAddress.Parse("8.8.8.8"), log.Properties["PreviousIpAddress"]);
            Assert.Equal(IPAddress.Parse("1.1.1.1"), log.Properties["PublicIpAddress"]);
            Assert.Collection(handler.Requests,
                request =>
                {
                    Assert.Equal("https://ip.example.com/", request.Uri.AbsoluteUri);
                    Assert.Null(request.Authorization);
                },
                request => Assert.Equal($"https://api.digitalocean.com/v2/domains/example.com/records?type=A&name={hostname.TrimEnd('.').ToLowerInvariant()}&per_page=200&page=1", request.Uri.AbsoluteUri),
                request =>
                {
                    Assert.Equal(HttpMethod.Patch, request.Method);
                    Assert.Equal("https://api.digitalocean.com/v2/domains/example.com/records/42", request.Uri.AbsoluteUri);
                    Assert.Equal("""{"data":"1.1.1.1"}""", request.Body);
                });
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task MatchingIp_SkipsPatchAndContinuesPolling()
    {
        using var handler = new StubHttpHandler(
            StubHttpHandler.Response("1.1.1.1"),
            StubHttpHandler.Response(UpdaterTests.Records("""{"id":42,"type":"A","name":"shop","data":"1.1.1.1"}""")),
            StubHttpHandler.Response("1.1.1.1"),
            StubHttpHandler.Response(UpdaterTests.Records("""{"id":42,"type":"A","name":"shop","data":"1.1.1.1"}""")));
        using var client = new HttpClient(handler);
        var logger = new RecordingLogger();
        var healthMonitor = new HealthMonitor(TimeProvider.System);
        using var service = new UpdaterService(client, logger, CreateConfiguration("UpdatePeriodMinutes", "0.005"), healthMonitor, TimeProvider.System);
        using var timeout = CreateTimeout();

        await service.StartAsync(timeout.Token);
        try
        {
            await handler.WaitForRequestsAsync(3, timeout.Token);
            Assert.Equal("healthy", healthMonitor.GetSnapshot().Status);
            var log = logger.Entries.First(entry => entry.Level == LogLevel.Information);
            Assert.Contains("already matches public IPv4 address", log.Message);
            Assert.Equal("shop", log.Properties["RecordName"]);
            Assert.Equal("example.com", log.Properties["Domain"]);
            Assert.Equal(42, log.Properties["RecordId"]);
            Assert.Equal(IPAddress.Parse("1.1.1.1"), log.Properties["PublicIpAddress"]);
            Assert.Equal("https://ip.example.com/", handler.Requests[2].Uri.AbsoluteUri);
            Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }
    }

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    public async Task InvalidRecordId_FailsCheckWithoutUpdatingDns(string recordIp)
    {
        using var handler = new StubHttpHandler(StubHttpHandler.Response("1.1.1.1"),
            StubHttpHandler.Response(UpdaterTests.Records($$"""{"id":0,"type":"A","name":"shop","data":"{{recordIp}}"}""")));
        using var client = new HttpClient(handler);
        var clock = new ManualTimeProvider();
        var healthMonitor = new HealthMonitor(clock);
        var logger = new RecordingLogger();
        using var service = new UpdaterService(client, logger, CreateConfiguration("UpdatePeriodMinutes", "0.5"), healthMonitor, clock);
        using var timeout = CreateTimeout();

        await service.StartAsync(timeout.Token);
        try
        {
            var retry = await clock.WaitForDelayAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromMinutes(1), retry.Duration);
            Assert.Equal("unhealthy", healthMonitor.GetSnapshot().Status);
            Assert.Null(healthMonitor.GetSnapshot().LastSuccessfulCheckUtc);
            var log = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
            Assert.IsType<FormatException>(log.Exception);
            Assert.Equal(2, handler.Requests.Length);
            Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }
    }

    [Theory]
    [InlineData(429, null, "0.005", 60)]
    [InlineData(429, 180, "0.005", 180)]
    [InlineData(429, 60, "15", 900)]
    [InlineData(502, null, "0.005", 60)]
    public async Task FailedUpdate_UsesAppropriateRetryDelayAndCanBeCancelled(int statusCode, int? retryAfterSeconds,
        string period, int expectedDelaySeconds)
    {
        var response = StubHttpHandler.Response("{}", (HttpStatusCode)statusCode);
        if (retryAfterSeconds.HasValue)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds.Value));
        }
        using var handler = new StubHttpHandler(response);
        using var client = new HttpClient(handler);
        var logger = new RecordingLogger();
        var healthMonitor = new HealthMonitor(TimeProvider.System);
        using var service = new UpdaterService(client, logger, CreateConfiguration("UpdatePeriodMinutes", period), healthMonitor, TimeProvider.System);
        using var timeout = CreateTimeout();

        await service.StartAsync(timeout.Token);
        try
        {
            var delay = await logger.RetryDelay.Task.WaitAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromSeconds(expectedDelaySeconds), delay);
            var log = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
            Assert.Equal("shop", log.Properties["RecordName"]);
            Assert.Equal("example.com", log.Properties["Domain"]);
            Assert.Equal(delay, log.Properties["RetryDelay"]);
            Assert.IsAssignableFrom<HttpRequestException>(log.Exception);
            var health = healthMonitor.GetSnapshot();
            Assert.Equal("unhealthy", health.Status);
            Assert.Equal(1, health.ConsecutiveFailures);
            Assert.Null(health.LastSuccessfulCheckUtc);
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }

        Assert.Single(handler.Requests);
        Assert.True(service.ExecuteTask!.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryBackoffDoublesToMaximumAndResetsAfterSuccessfulCheck(bool patchRequired)
    {
        int[] retryMinutes = [1, 2, 4, 8, 15, 15];
        var responses = retryMinutes.Select(_ => StubHttpHandler.Response("{}", HttpStatusCode.BadGateway)).ToList();
        responses.Add(StubHttpHandler.Response("1.1.1.1"));
        responses.Add(RecordResponse(patchRequired ? "8.8.8.8" : "1.1.1.1"));
        if (patchRequired)
        {
            responses.Add(StubHttpHandler.Response("{}"));
        }
        responses.Add(StubHttpHandler.Response("{}", HttpStatusCode.BadGateway));

        using var handler = new StubHttpHandler([.. responses]);
        using var client = new HttpClient(handler);
        var clock = new ManualTimeProvider();
        var healthMonitor = new HealthMonitor(clock);
        using var service = new UpdaterService(client, NullLogger<UpdaterService>.Instance,
            CreateConfiguration("UpdatePeriodMinutes", "0.5"), healthMonitor, clock);
        using var timeout = CreateTimeout();

        await service.StartAsync(timeout.Token);
        try
        {
            for (var i = 0; i < retryMinutes.Length; i++)
            {
                var retry = await clock.WaitForDelayAsync(timeout.Token);
                Assert.Equal(TimeSpan.FromMinutes(retryMinutes[i]), retry.Duration);
                Assert.Equal(i + 1, handler.Requests.Length);
                Assert.Equal("unhealthy", healthMonitor.GetSnapshot().Status);
                Assert.Equal(i + 1, healthMonitor.GetSnapshot().ConsecutiveFailures);
                retry.Elapse();
            }

            var pollingDelay = await clock.WaitForDelayAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromSeconds(30), pollingDelay.Duration);
            Assert.Equal(patchRequired ? 9 : 8, handler.Requests.Length);
            Assert.Equal(patchRequired ? 1 : 0, handler.Requests.Count(request => request.Method == HttpMethod.Patch));
            var successTime = clock.GetUtcNow();
            Assert.Equal(new HealthSnapshot("healthy", successTime, successTime, 0), healthMonitor.GetSnapshot());
            pollingDelay.Elapse();

            var nextRetry = await clock.WaitForDelayAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromMinutes(1), nextRetry.Duration);
            Assert.Equal(patchRequired ? 10 : 9, handler.Requests.Length);
            Assert.Equal(new HealthSnapshot("unhealthy", clock.GetUtcNow(), successTime, 1), healthMonitor.GetSnapshot());
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task RetryAfterExtendsDelayWithoutChangingBackoffAndPollingIntervalRemainsMinimum()
    {
        var longRetry = StubHttpHandler.Response("{}", HttpStatusCode.TooManyRequests);
        longRetry.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(20));
        var shortRetry = StubHttpHandler.Response("{}", HttpStatusCode.TooManyRequests);
        shortRetry.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
        using var handler = new StubHttpHandler(longRetry, StubHttpHandler.Response("{}", HttpStatusCode.BadGateway),
            shortRetry, StubHttpHandler.Response("{}", HttpStatusCode.BadGateway));
        using var client = new HttpClient(handler);
        var clock = new ManualTimeProvider();
        using var service = new UpdaterService(client, NullLogger<UpdaterService>.Instance,
            CreateConfiguration("UpdatePeriodMinutes", "5"), new HealthMonitor(clock), clock);
        using var timeout = CreateTimeout();

        await service.StartAsync(timeout.Token);
        try
        {
            int[] expectedMinutes = [20, 5, 5, 8];
            for (var i = 0; i < expectedMinutes.Length; i++)
            {
                var retry = await clock.WaitForDelayAsync(timeout.Token);
                Assert.Equal(TimeSpan.FromMinutes(expectedMinutes[i]), retry.Duration);
                Assert.Equal(i + 1, handler.Requests.Length);
                if (i < expectedMinutes.Length - 1)
                {
                    retry.Elapse();
                }
            }
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }
        Assert.Equal(4, handler.Requests.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongRetryAfterWaitsInChunksAndSupportsCancellation(bool cancelDuringSecondChunk)
    {
        var retryAfter = TimeSpan.FromDays(60);
        var maximumDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        var response = StubHttpHandler.Response("{}", HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
        using var handler = new StubHttpHandler(response, StubHttpHandler.Response("{}", HttpStatusCode.BadGateway));
        using var client = new HttpClient(handler);
        var clock = new ManualTimeProvider();
        using var service = new UpdaterService(client, NullLogger<UpdaterService>.Instance,
            CreateConfiguration("UpdatePeriodMinutes", "0.5"), new HealthMonitor(clock), clock);
        using var timeout = CreateTimeout();
        ManualTimeProvider.PendingDelay secondChunk;

        await service.StartAsync(timeout.Token);
        try
        {
            var firstChunk = await clock.WaitForDelayAsync(timeout.Token);
            Assert.Equal(maximumDelay, firstChunk.Duration);
            Assert.Single(handler.Requests);
            firstChunk.Elapse();

            secondChunk = await clock.WaitForDelayAsync(timeout.Token);
            Assert.Equal(retryAfter - maximumDelay, secondChunk.Duration);
            Assert.Single(handler.Requests);

            if (!cancelDuringSecondChunk)
            {
                secondChunk.Elapse();
                var nextRetry = await clock.WaitForDelayAsync(timeout.Token);
                Assert.Equal(TimeSpan.FromMinutes(2), nextRetry.Duration);
                Assert.Equal(2, handler.Requests.Length);
            }
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }

        Assert.True(secondChunk.IsDisposed);
        Assert.True(service.ExecuteTask!.IsCompleted);
        Assert.Equal(cancelDuringSecondChunk ? 1 : 2, handler.Requests.Length);
    }

    [Fact]
    public async Task FailedPatchRetriesFullCheckAndSkipsPatchIfRecordAlreadyChanged()
    {
        using var handler = new StubHttpHandler(StubHttpHandler.Response("1.1.1.1"), RecordResponse("8.8.8.8"),
            StubHttpHandler.Response("{}", HttpStatusCode.BadGateway), StubHttpHandler.Response("1.1.1.1"), RecordResponse("1.1.1.1"));
        using var client = new HttpClient(handler);
        var clock = new ManualTimeProvider();
        var healthMonitor = new HealthMonitor(clock);
        var logger = new RecordingLogger();
        using var service = new UpdaterService(client, logger,
            CreateConfiguration("UpdatePeriodMinutes", "0.5"), healthMonitor, clock);
        using var timeout = CreateTimeout();

        await service.StartAsync(timeout.Token);
        try
        {
            var retry = await clock.WaitForDelayAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromMinutes(1), retry.Duration);
            Assert.Equal("unhealthy", healthMonitor.GetSnapshot().Status);
            Assert.Equal(3, handler.Requests.Length);
            Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Information);
            retry.Elapse();

            var pollingDelay = await clock.WaitForDelayAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromSeconds(30), pollingDelay.Duration);
            Assert.Equal("healthy", healthMonitor.GetSnapshot().Status);
            var log = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
            Assert.Contains("already matches public IPv4 address", log.Message);
            Assert.Collection(handler.Requests,
                request => Assert.Equal("https://ip.example.com/", request.Uri.AbsoluteUri),
                request => Assert.Equal(HttpMethod.Get, request.Method),
                request => Assert.Equal(HttpMethod.Patch, request.Method),
                request => Assert.Equal("https://ip.example.com/", request.Uri.AbsoluteUri),
                request => Assert.Equal(HttpMethod.Get, request.Method));
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }
    }

    private static HttpResponseMessage RecordResponse(string address) =>
        StubHttpHandler.Response(UpdaterTests.Records($$"""{"id":42,"type":"A","name":"shop","data":"{{address}}"}"""));

    private static IConfiguration CreateConfiguration(string key, string? value)
    {
        var values = new Dictionary<string, string?>
        {
            ["TargetDomain"] = "example.com",
            ["TargetHostName"] = "shop.example.com",
            ["DigitalOceanAccessToken"] = "test-token",
            ["GetPublicIpUrl"] = "https://ip.example.com/",
            ["UpdatePeriodMinutes"] = "15"
        };
        values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static CancellationTokenSource CreateTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }

    private sealed record LogEntry(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Properties, Exception? Exception);

    private sealed class RecordingLogger : ILogger<UpdaterService>
    {
        private readonly ConcurrentQueue<LogEntry> entries = new();

        public LogEntry[] Entries => entries.ToArray();
        public TaskCompletionSource<TimeSpan> RetryDelay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> properties)
            {
                var fields = properties.ToDictionary(property => property.Key, property => property.Value);
                entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), fields, exception));
                if (fields.TryGetValue("RetryDelay", out var value) && value is TimeSpan delay)
                {
                    RetryDelay.TrySetResult(delay);
                }
            }
        }
    }
}
