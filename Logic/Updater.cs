using DoDdns.Data;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DoDdns.Logic;
internal static class Updater
{
    private const int PublicIpResponseLimit = 1024;
    private const int DomainRecordsResponseLimit = 1024 * 1024; // Up to 200 records per page.
    private const int MaximumDomainRecordPages = 10;
    private const int PatchResponseLimit = 64 * 1024;

    // Non-globally reachable ranges from the IANA IPv4 Special-Purpose Address Registry, plus multicast.
    private static readonly IPNetwork[] NonPublicIpv4Networks =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4")
    ];

    public static async Task<IPAddress> GetHostIp(HttpClient httpClient, Uri getPublicIpUrl, CancellationToken cancelToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, getPublicIpUrl);
        var responseText = (await ReadResponse(httpClient, request, PublicIpResponseLimit, cancelToken)).Trim();

        if (!IPAddress.TryParse(responseText, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork ||
            address.ToString() != responseText)
        {
            throw new FormatException("The public IP endpoint must return an IPv4 address in canonical dotted-decimal notation");
        }

        // These two globally reachable anycast addresses are exceptions within 192.0.0.0/24.
        if (responseText != "192.0.0.9" && responseText != "192.0.0.10" &&
            NonPublicIpv4Networks.Any(network => network.Contains(address)))
        {
            throw new FormatException("The public IP endpoint must return a publicly routable IPv4 address");
        }

        return address;
    }

    /// <summary>
    /// https://docs.digitalocean.com/reference/api/api-reference/#operation/domains_list_records
    /// </summary>
    public static async Task<DomainRecord> GetTargetDomainRecord(HttpClient httpClient, string accessToken, string targetDomain, string targetName, CancellationToken cancelToken)
    {
        DomainRecord? targetRecord = null;
        var fullyQualifiedName = targetName == "@" ? targetDomain : $"{targetName}.{targetDomain}";

        for (var page = 1; page <= MaximumDomainRecordPages; page++)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, $"https://api.digitalocean.com/v2/domains/{targetDomain}/records?type=A&name={Uri.EscapeDataString(fullyQualifiedName)}&per_page=200&page={page}");
            request.Headers.Authorization = new("Bearer", accessToken);
            var responseText = await ReadResponse(httpClient, request, DomainRecordsResponseLimit, cancelToken);
            var domainRecordsResult = JsonSerializer.Deserialize<DomainRecordsResponse>(responseText) ?? throw new Exception("Failed to deserialize DomainRecordsResult");
            foreach (var record in domainRecordsResult.DomainRecords.Where(x => x.Type == "A" && string.Equals(x.Name, targetName, StringComparison.OrdinalIgnoreCase)))
            {
                if (targetRecord != null)
                {
                    throw new InvalidOperationException($"Multiple A records named '{targetName}' were found in domain '{targetDomain}'. Exactly one matching A record is required");
                }

                targetRecord = record;
            }

            if (string.IsNullOrEmpty(domainRecordsResult.Links?.Pages?.Next))
            {
                var record = targetRecord ?? throw new InvalidOperationException($"No A record named '{targetName}' was found in domain '{targetDomain}'");
                if (record.Id <= 0)
                {
                    throw new FormatException($"DigitalOcean returned an invalid record ID for A record '{targetName}' in domain '{targetDomain}'. A positive integer is required");
                }

                return record;
            }
        }

        throw new InvalidOperationException($"DNS record lookup for '{fullyQualifiedName}' exceeded the limit of {MaximumDomainRecordPages} pages");
    }

    /// <summary>
    /// https://docs.digitalocean.com/reference/api/api-reference/#operation/domains_patch_record
    /// </summary>
    public static async Task UpdateDomainRecord(HttpClient httpClient, string accessToken, string targetDomain, DomainRecord domainRecord, IPAddress newIpAddress, CancellationToken cancelToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(domainRecord.Id);
        using HttpRequestMessage request = new(HttpMethod.Patch, $"https://api.digitalocean.com/v2/domains/{targetDomain}/records/{domainRecord.Id}");
        request.Headers.Authorization = new("Bearer", accessToken);
        PatchDomainRecordRequest patchDomainRecordRequest = new(newIpAddress.ToString());
        request.Content = new StringContent(JsonSerializer.Serialize(patchDomainRecordRequest), Encoding.UTF8, "application/json");
        await ReadResponse(httpClient, request, PatchResponseLimit, cancelToken);
    }

    private static async Task<string> ReadResponse(HttpClient httpClient, HttpRequestMessage request, int maximumBytes, CancellationToken cancelToken)
    {
        // ResponseHeadersRead avoids the default full-body buffering, but HttpClient.Timeout
        // then only covers receipt of headers. Keep the same timeout for the body as well.
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
        requestTimeout.CancelAfter(httpClient.Timeout);

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token);
        EnsureSuccessStatusCode(response);

        await response.Content.LoadIntoBufferAsync(maximumBytes, requestTimeout.Token);
        return await response.Content.ReadAsStringAsync(requestTimeout.Token);
    }

    private static void EnsureSuccessStatusCode(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var retryAfter = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - now;

        // DigitalOcean supplies an explicit Retry-After for burst throttling and a
        // Unix timestamp for the hourly quota reset. Prefer the explicit delay.
        if (response.StatusCode == HttpStatusCode.TooManyRequests &&
            (retryAfter == null || retryAfter <= TimeSpan.Zero) &&
            response.Headers.TryGetValues("ratelimit-reset", out var resetValues) &&
            long.TryParse(resetValues.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var resetSeconds) &&
            resetSeconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            retryAfter = DateTimeOffset.FromUnixTimeSeconds(resetSeconds) - now;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests || retryAfter > TimeSpan.Zero)
        {
            throw new HttpRetryException(response.StatusCode, retryAfter);
        }

        response.EnsureSuccessStatusCode();
    }
}

internal sealed class HttpRetryException(HttpStatusCode statusCode, TimeSpan? retryAfter)
    : HttpRequestException($"HTTP request failed with status code {(int)statusCode} ({statusCode})", null, statusCode)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
