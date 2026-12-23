using DoDdns.Data;
using DoDdns.Logic;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace DoDdns.Tests;

public sealed class UpdaterTests
{
    private static readonly Uri IpEndpoint = new("https://ip.example.com/");

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData(" 1.1.1.1\r\n")]
    [InlineData("192.0.0.9")]
    [InlineData("192.0.0.10")]
    public async Task GetHostIp_AcceptsPublicCanonicalIpv4(string value)
    {
        using var client = new HttpClient(new StubHttpHandler(StubHttpHandler.Response(value)));

        var address = await Updater.GetHostIp(client, IpEndpoint, TestContext.Current.CancellationToken);

        Assert.Equal(value.Trim(), address.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("8.8.2056")]
    [InlineData("008.008.008.008")]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("172.16.0.1")]
    [InlineData("192.0.0.8")]
    [InlineData("192.0.2.1")]
    [InlineData("192.168.0.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    public async Task GetHostIp_RejectsInvalidOrNonPublicAddresses(string value)
    {
        using var client = new HttpClient(new StubHttpHandler(StubHttpHandler.Response(value)));

        await Assert.ThrowsAsync<FormatException>(() => Updater.GetHostIp(client, IpEndpoint, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetHostIp_RejectsOversizedResponse(bool unknownLength)
    {
        var response = ResponseWithLength(new string(' ', 1024) + "1.1.1.1", unknownLength);
        using var client = new HttpClient(new StubHttpHandler(response));

        await Assert.ThrowsAsync<HttpRequestException>(() => Updater.GetHostIp(client, IpEndpoint, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetHostIp_AcceptsResponseAtSizeLimit()
    {
        var response = ResponseWithLength("1.1.1.1".PadRight(1024), unknownLength: true);
        using var client = new HttpClient(new StubHttpHandler(response));

        var address = await Updater.GetHostIp(client, IpEndpoint, TestContext.Current.CancellationToken);

        Assert.Equal("1.1.1.1", address.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetTargetDomainRecord_RejectsOversizedResponse(bool unknownLength)
    {
        var records = Records("""{"id":42,"type":"A","name":"shop","data":"8.8.8.8"}""");
        var response = ResponseWithLength(records.PadRight(1024 * 1024 + 1), unknownLength);
        using var client = new HttpClient(new StubHttpHandler(response));

        await Assert.ThrowsAsync<HttpRequestException>(() => Updater.GetTargetDomainRecord(client, "test-token", "example.com", "shop", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateDomainRecord_RejectsOversizedResponse(bool unknownLength)
    {
        var response = ResponseWithLength("{}".PadRight(64 * 1024 + 1), unknownLength);
        using var client = new HttpClient(new StubHttpHandler(response));

        await Assert.ThrowsAsync<HttpRequestException>(() => Updater.UpdateDomainRecord(client, "test-token", "example.com",
            new DomainRecord(42, "A", "shop", "8.8.8.8"), IPAddress.Parse("1.1.1.1"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RateLimit_DoesNotReadErrorResponseBody()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new BlockingContent() };
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
        using var client = new HttpClient(new StubHttpHandler(response)) { Timeout = TimeSpan.FromSeconds(2) };

        var exception = await Assert.ThrowsAsync<HttpRetryException>(() => Updater.GetHostIp(client, IpEndpoint, TestContext.Current.CancellationToken));

        Assert.Equal(TimeSpan.FromSeconds(90), exception.RetryAfter);
    }

    [Fact]
    public async Task GetHostIp_HttpClientTimeoutAppliesToResponseBody()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new BlockingContent() };
        using var client = new HttpClient(new StubHttpHandler(response)) { Timeout = TimeSpan.FromMilliseconds(100) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Updater.GetHostIp(client, IpEndpoint, timeout.Token));

        Assert.False(timeout.IsCancellationRequested);
    }

    [Fact]
    public async Task GetTargetDomainRecord_FindsOneMatchingARecordAcrossPages()
    {
        using var handler = new StubHttpHandler(
            StubHttpHandler.Response(Records("""{"id":1,"type":"A","name":"other","data":"8.8.8.8"}""", hasNext: true)),
            StubHttpHandler.Response(Records("""{"id":2,"type":"AAAA","name":"shop","data":"::1"},{"id":3,"type":"A","name":"SHOP","data":"1.1.1.1"}""")));
        using var client = new HttpClient(handler);

        var record = await Updater.GetTargetDomainRecord(client, "test-token", "example.com", "shop", TestContext.Current.CancellationToken);

        Assert.Equal(3, record.Id);
        Assert.Equal("1.1.1.1", record.Data);
        Assert.Collection(handler.Requests,
            request => Assert.Equal("?type=A&name=shop.example.com&per_page=200&page=1", request.Uri.Query),
            request => Assert.Equal("?type=A&name=shop.example.com&per_page=200&page=2", request.Uri.Query));
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.digitalocean.com/v2/domains/example.com/records", request.Uri.GetLeftPart(UriPartial.Path));
            Assert.Equal("Bearer test-token", request.Authorization);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetTargetDomainRecord_EnforcesPageLimit(bool hasMorePages)
    {
        var responses = Enumerable.Range(1, 9)
            .Select(_ => StubHttpHandler.Response(Records("", hasNext: true)))
            .Append(StubHttpHandler.Response(Records("""{"id":42,"type":"A","name":"shop","data":"1.1.1.1"}""", hasNext: hasMorePages)))
            .ToArray();
        using var handler = new StubHttpHandler(responses);
        using var client = new HttpClient(handler);

        if (hasMorePages)
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Updater.GetTargetDomainRecord(client, "test-token", "example.com", "shop", TestContext.Current.CancellationToken));
            Assert.Contains("exceeded the limit of 10 pages", exception.Message);
        }
        else
        {
            var record = await Updater.GetTargetDomainRecord(client, "test-token", "example.com", "shop", TestContext.Current.CancellationToken);
            Assert.Equal(42, record.Id);
        }

        Assert.Equal(10, handler.Requests.Length);
        Assert.Equal("?type=A&name=shop.example.com&per_page=200&page=10", handler.Requests[^1].Uri.Query);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetTargetDomainRecord_RejectsDuplicateRecords(bool separatePages)
    {
        const string first = """{"id":1,"type":"A","name":"shop","data":"8.8.8.8"}""";
        const string second = """{"id":2,"type":"A","name":"SHOP","data":"1.1.1.1"}""";
        using var handler = new StubHttpHandler(separatePages
            ? [StubHttpHandler.Response(Records(first, hasNext: true)), StubHttpHandler.Response(Records(second))]
            : [StubHttpHandler.Response(Records(first + "," + second))]);
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Updater.GetTargetDomainRecord(client, "test-token", "example.com", "shop", TestContext.Current.CancellationToken));

        Assert.Contains("Multiple A records", exception.Message);
        Assert.Equal(separatePages ? 2 : 1, handler.Requests.Length);
    }

    [Fact]
    public async Task GetTargetDomainRecord_RejectsMissingRecord()
    {
        using var client = new HttpClient(new StubHttpHandler(StubHttpHandler.Response(Records(""))));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Updater.GetTargetDomainRecord(client, "test-token", "example.com", "shop", TestContext.Current.CancellationToken));

        Assert.Contains("No A record", exception.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"id\":0,")]
    [InlineData("\"id\":-1,")]
    public async Task GetTargetDomainRecord_RejectsMissingOrNonPositiveId(string idMember)
    {
        var records = Records($$"""{ {{idMember}}"type":"A","name":"shop","data":"1.1.1.1"}""");
        using var client = new HttpClient(new StubHttpHandler(StubHttpHandler.Response(records)));

        var exception = await Assert.ThrowsAsync<FormatException>(() => Updater.GetTargetDomainRecord(client, "test-token",
            "example.com", "shop", TestContext.Current.CancellationToken));

        Assert.Contains("invalid record ID", exception.Message);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"42\"")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    public async Task GetTargetDomainRecord_RejectsInvalidIdRepresentation(string idValue)
    {
        var records = Records($$"""{"id":{{idValue}},"type":"A","name":"shop","data":"1.1.1.1"}""");
        using var client = new HttpClient(new StubHttpHandler(StubHttpHandler.Response(records)));

        await Assert.ThrowsAsync<JsonException>(() => Updater.GetTargetDomainRecord(client, "test-token",
            "example.com", "shop", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task UpdateDomainRecord_RejectsNonPositiveIdWithoutSendingRequest(int id)
    {
        using var handler = new StubHttpHandler();
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Updater.UpdateDomainRecord(client, "test-token", "example.com",
            new DomainRecord(id, "A", "shop", "8.8.8.8"), IPAddress.Parse("1.1.1.1"), TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UpdateDomainRecord_SendsOnlyNewAddressToRecordId()
    {
        using var handler = new StubHttpHandler(StubHttpHandler.Response("{}"));
        using var client = new HttpClient(handler);

        await Updater.UpdateDomainRecord(client, "test-token", "example.com", new DomainRecord(42, "A", "shop", "8.8.8.8"),
            IPAddress.Parse("1.1.1.1"), TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal("https://api.digitalocean.com/v2/domains/example.com/records/42", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer test-token", request.Authorization);
        Assert.Equal("application/json", request.ContentType);
        Assert.Equal("""{"data":"1.1.1.1"}""", request.Body);
    }

    [Fact]
    public async Task RateLimit_ExplicitRetryAfterTakesPrecedenceOverQuotaReset()
    {
        var response = StubHttpHandler.Response("{}", HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
        response.Headers.Add("ratelimit-reset", DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds().ToString());
        using var client = new HttpClient(new StubHttpHandler(response));

        var exception = await Assert.ThrowsAsync<HttpRetryException>(() =>
            Updater.GetTargetDomainRecord(client, "test-token", "example.com", "shop", TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.TooManyRequests, exception.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(90), exception.RetryAfter);
    }

    [Fact]
    public async Task RateLimit_UsesQuotaResetWhenRetryAfterIsMissing()
    {
        var response = StubHttpHandler.Response("{}", HttpStatusCode.TooManyRequests);
        response.Headers.Add("ratelimit-reset", DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString());
        using var client = new HttpClient(new StubHttpHandler(response));

        var exception = await Assert.ThrowsAsync<HttpRetryException>(() =>
            Updater.UpdateDomainRecord(client, "test-token", "example.com", new DomainRecord(42, "A", "shop", "8.8.8.8"),
                IPAddress.Parse("1.1.1.1"), TestContext.Current.CancellationToken));

        Assert.InRange(exception.RetryAfter!.Value, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-an-epoch")]
    [InlineData("9999999999999999999")]
    public async Task RateLimit_MissingOrMalformedResetStillReportsThrottling(string? reset)
    {
        var response = StubHttpHandler.Response("{}", HttpStatusCode.TooManyRequests);
        if (reset != null)
        {
            response.Headers.TryAddWithoutValidation("ratelimit-reset", reset);
        }
        using var client = new HttpClient(new StubHttpHandler(response));

        var exception = await Assert.ThrowsAsync<HttpRetryException>(() =>
            Updater.GetHostIp(client, IpEndpoint, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.TooManyRequests, exception.StatusCode);
        Assert.Null(exception.RetryAfter);
    }

    [Fact]
    public async Task ServiceUnavailable_UsesHttpDateRetryAfter()
    {
        var response = StubHttpHandler.Response("{}", HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(3));
        using var client = new HttpClient(new StubHttpHandler(response));

        var exception = await Assert.ThrowsAsync<HttpRetryException>(() =>
            Updater.GetHostIp(client, IpEndpoint, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
        Assert.InRange(exception.RetryAfter!.Value, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
    }

    internal static string Records(string records, bool hasNext = false) =>
        "{\"domain_records\":[" + records + "],\"links\":" +
        (hasNext ? "{\"pages\":{\"next\":\"https://api.digitalocean.com/v2/domains/example.com/records?page=2\"}}" : "{}") + "}";

    private static HttpResponseMessage ResponseWithLength(string body, bool unknownLength) =>
        new(HttpStatusCode.OK) { Content = unknownLength ? new UnknownLengthContent(body) : new StringContent(body) };

    private sealed class UnknownLengthContent(string body) : ByteArrayContent(Encoding.UTF8.GetBytes(body))
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class BlockingContent : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }
}
