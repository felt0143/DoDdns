using DoDdns.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DoDdns.Logic;
internal static class Updater
{
    public static async Task<IPAddress> GetHostIp(HttpClient httpClient, string getPublicIpUrl, CancellationToken cancelToken)
    {
        using var response = await httpClient.GetAsync(getPublicIpUrl, cancelToken);

        response.EnsureSuccessStatusCode();

        var responseText = await response.Content.ReadAsStringAsync(cancelToken);

        if (!IPAddress.TryParse(responseText.Trim(), out var address) || address.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new FormatException("The public IP endpoint must return an IPv4 address");
        }

        return address;
    }

    /// <summary>
    /// https://docs.digitalocean.com/reference/api/api-reference/#operation/domains_list_records
    /// </summary>
    public static async Task<DomainRecord> GetTargetDomainRecord(HttpClient httpClient, string accessToken, string targetDomain, string targetName, CancellationToken cancelToken)
    {
        DomainRecord? targetRecord = null;

        for (var page = 1; ; page++)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, $"https://api.digitalocean.com/v2/domains/{targetDomain}/records?type=A&per_page=200&page={page}");
            request.Headers.Authorization = new("Bearer", accessToken);
            using var response = await httpClient.SendAsync(request, cancelToken);

            response.EnsureSuccessStatusCode();

            var responseText = await response.Content.ReadAsStringAsync(cancelToken);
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
                return targetRecord ?? throw new InvalidOperationException($"No A record named '{targetName}' was found in domain '{targetDomain}'");
            }
        }
    }

    /// <summary>
    /// https://docs.digitalocean.com/reference/api/api-reference/#operation/domains_patch_record
    /// </summary>
    public static async Task UpdateDomainRecord(HttpClient httpClient, string accessToken, string targetDomain, DomainRecord domainRecord, IPAddress newIpAddress, CancellationToken cancelToken)
    {

        using HttpRequestMessage request = new(HttpMethod.Patch, $"https://api.digitalocean.com/v2/domains/{targetDomain}/records/{domainRecord.Id}");
        request.Headers.Authorization = new("Bearer", accessToken);
        PatchDomainRecordRequest patchDomainRecordRequest = new(newIpAddress.ToString());
        request.Content = new StringContent(JsonSerializer.Serialize(patchDomainRecordRequest), Encoding.UTF8, "application/json");
        using var response = await httpClient.SendAsync(request, cancelToken);

        response.EnsureSuccessStatusCode();

        var responseText = await response.Content.ReadAsStringAsync(cancelToken);

        Console.WriteLine(responseText);
    }
}
