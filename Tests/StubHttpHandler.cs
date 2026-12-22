using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;

namespace DoDdns.Tests;

internal sealed class StubHttpHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
{
    private readonly ConcurrentQueue<CapturedRequest> requests = new();
    private readonly Channel<CapturedRequest> observedRequests = Channel.CreateUnbounded<CapturedRequest>();
    private int requestCount;

    public CapturedRequest[] Requests => requests.ToArray();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var captured = new CapturedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
            request.Content?.Headers.ContentType?.MediaType,
            request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
        requests.Enqueue(captured);
        var responseIndex = Interlocked.Increment(ref requestCount) - 1;
        await observedRequests.Writer.WriteAsync(captured, cancellationToken);
        if (responseIndex >= responses.Length)
        {
            throw new InvalidOperationException("Unexpected HTTP request");
        }

        return responses[responseIndex];
    }

    public async Task WaitForRequestsAsync(int count, CancellationToken cancellationToken)
    {
        for (var i = 0; i < count; i++)
        {
            await observedRequests.Reader.ReadAsync(cancellationToken);
        }
    }

    public static HttpResponseMessage Response(string content, HttpStatusCode statusCode = HttpStatusCode.OK)
        => new(statusCode) { Content = new StringContent(content) };
}

internal sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? Authorization, string? ContentType, string? Body);
