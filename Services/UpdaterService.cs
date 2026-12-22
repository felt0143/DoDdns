using DoDdns.Logic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace DoDdns.Services;
internal class UpdaterService : BackgroundService
{
    private const string TargetDomain = "TargetDomain";
    private const string TargetHostName = "TargetHostName";
    private const string AccessToken = "DigitalOceanAccessToken";
    private const string GetPublicIpUrl = "GetPublicIpUrl";
    private const string UpdatePeriodMinutes = "UpdatePeriodMinutes";

    private readonly HttpClient httpClient;
    private readonly ILogger<UpdaterService> logger;
    private readonly string targetDomain;
    private readonly string targetName;
    private readonly string accessToken;
    private readonly Uri getPublicIpUrl;
    private readonly TimeSpan updatePeriod;

    public UpdaterService(HttpClient httpClient, ILogger<UpdaterService> logger, IConfiguration configuration)
    {
        this.httpClient = httpClient;
        this.logger = logger;

        targetDomain = NormalizeDnsName(configuration[TargetDomain], TargetDomain);
        var targetHostName = NormalizeDnsName(configuration[TargetHostName], TargetHostName);
        var accessToken = configuration[AccessToken];
        if (string.IsNullOrWhiteSpace(accessToken) || !Regex.IsMatch(accessToken, @"\A[A-Za-z0-9._~+/-]+=*\z"))
        {
            throw new ArgumentException($"{AccessToken} must contain a valid bearer token without whitespace", AccessToken);
        }
        this.accessToken = accessToken;

        if (!Uri.TryCreate(configuration[GetPublicIpUrl], UriKind.Absolute, out var getPublicIpUrl) ||
            getPublicIpUrl.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException($"{GetPublicIpUrl} must be an absolute HTTPS URL", GetPublicIpUrl);
        }
        this.getPublicIpUrl = getPublicIpUrl;

        if (!double.TryParse(configuration[UpdatePeriodMinutes], NumberStyles.Float, CultureInfo.InvariantCulture, out var updatePeriodMinutes))
        {
            throw new ArgumentException($"{UpdatePeriodMinutes} must be configured as a number of minutes using a period as the decimal separator", UpdatePeriodMinutes);
        }

        var minimumPeriod = TimeSpan.FromMilliseconds(1);
        var maximumPeriod = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        if (!double.IsFinite(updatePeriodMinutes) ||
            updatePeriodMinutes < minimumPeriod.TotalMinutes ||
            updatePeriodMinutes > maximumPeriod.TotalMinutes)
        {
            throw new ArgumentOutOfRangeException(UpdatePeriodMinutes,
                FormattableString.Invariant($"The update interval must be between {minimumPeriod.TotalMinutes} and {maximumPeriod.TotalMinutes} minutes"));
        }

        updatePeriod = TimeSpan.FromMinutes(updatePeriodMinutes);
        var domainSuffix = $".{targetDomain}";
        if (targetHostName == targetDomain)
        {
            targetName = "@";
        }
        else if (targetHostName.EndsWith(domainSuffix, StringComparison.Ordinal))
        {
            targetName = targetHostName[..^domainSuffix.Length];
        }
        else
        {
            throw new ArgumentException($"{TargetHostName} must be within {TargetDomain}", TargetHostName);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delayTask = Task.Delay(updatePeriod, stoppingToken);

            try
            {
                await Update(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to update DNS record, will retry");
            }

            await delayTask;
        }

        async Task Update(CancellationToken stoppingToken)
        {
            var hostIp = await Updater.GetHostIp(httpClient, getPublicIpUrl, stoppingToken);
            var targetDomainRecord = await Updater.GetTargetDomainRecord(httpClient, accessToken, targetDomain, targetName, stoppingToken);
            if (!IPAddress.TryParse(targetDomainRecord.Data, out var targetIp) || targetIp.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new FormatException("DigitalOcean returned an A record without a valid IPv4 address");
            }

            logger.LogInformation("The target's DNS record contains {targetPublicIpAddress}", targetIp);
            logger.LogInformation("The host's public IP is {hostPublicIpAddress}", hostIp);

            if (hostIp.Equals(targetIp))
            {
                return;
            }

            await Updater.UpdateDomainRecord(httpClient, accessToken, targetDomain, targetDomainRecord, hostIp, stoppingToken);
        }
    }

    private static string NormalizeDnsName(string? value, string configurationKey)
    {
        var name = value?.Trim() ?? string.Empty;
        if (Uri.CheckHostName(name) != UriHostNameType.Dns)
        {
            throw new ArgumentException($"{configurationKey} must be a valid DNS name", configurationKey);
        }

        name = new IdnMapping().GetAscii(name).ToLowerInvariant();
        if (name.EndsWith('.'))
        {
            name = name[..^1];
        }

        if (name.EndsWith('.') || Uri.CheckHostName(name) != UriHostNameType.Dns)
        {
            throw new ArgumentException($"{configurationKey} must be a valid DNS name", configurationKey);
        }

        return name;
    }
}
