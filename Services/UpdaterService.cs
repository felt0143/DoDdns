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
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaximumRetryBackoff = TimeSpan.FromMinutes(15);

    private readonly HttpClient httpClient;
    private readonly ILogger<UpdaterService> logger;
    private readonly HealthMonitor healthMonitor;
    private readonly TimeProvider timeProvider;
    private readonly string targetDomain;
    private readonly string targetName;
    private readonly string accessToken;
    private readonly Uri getPublicIpUrl;
    private readonly TimeSpan updatePeriod;

    public UpdaterService(HttpClient httpClient, ILogger<UpdaterService> logger, IConfiguration configuration,
        HealthMonitor healthMonitor, TimeProvider timeProvider)
    {
        this.httpClient = httpClient;
        this.logger = logger;
        this.healthMonitor = healthMonitor;
        this.timeProvider = timeProvider;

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
        var maximumPeriod = MaximumDelay;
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
        var retryBackoff = InitialRetryDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            var startedAt = timeProvider.GetTimestamp();
            TimeSpan delay;

            try
            {
                await Update(stoppingToken);
                healthMonitor.RecordSuccess(updatePeriod);
                retryBackoff = InitialRetryDelay;
                delay = updatePeriod - timeProvider.GetElapsedTime(startedAt);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                healthMonitor.RecordFailure();
                delay = updatePeriod > retryBackoff ? updatePeriod : retryBackoff;
                if (ex is HttpRetryException { RetryAfter: { } retryAfter } && retryAfter > delay)
                {
                    delay = retryAfter;
                }

                logger.LogError(ex, "Failed to check or update DNS A record {RecordName} in {Domain}, will retry in {RetryDelay}",
                    targetName, targetDomain, delay);
                retryBackoff = TimeSpan.FromTicks(Math.Min(retryBackoff.Ticks * 2, MaximumRetryBackoff.Ticks));
            }

            // Task.Delay has a maximum supported duration. Honor longer server delays in chunks.
            while (delay > MaximumDelay)
            {
                await Task.Delay(MaximumDelay, timeProvider, stoppingToken);
                delay -= MaximumDelay;
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, timeProvider, stoppingToken);
            }
        }

        async Task Update(CancellationToken stoppingToken)
        {
            var hostIp = await Updater.GetHostIp(httpClient, getPublicIpUrl, stoppingToken);
            var targetDomainRecord = await Updater.GetTargetDomainRecord(httpClient, accessToken, targetDomain, targetName, stoppingToken);
            if (!IPAddress.TryParse(targetDomainRecord.Data, out var targetIp) || targetIp.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new FormatException("DigitalOcean returned an A record without a valid IPv4 address");
            }

            if (hostIp.Equals(targetIp))
            {
                logger.LogInformation("DNS A record {RecordName} in {Domain} (ID {RecordId}) already matches public IPv4 address {PublicIpAddress}",
                    targetName, targetDomain, targetDomainRecord.Id, hostIp);
                return;
            }

            logger.LogDebug("Updating DNS A record {RecordName} in {Domain} (ID {RecordId}) from {PreviousIpAddress} to {PublicIpAddress}",
                targetName, targetDomain, targetDomainRecord.Id, targetIp, hostIp);
            await Updater.UpdateDomainRecord(httpClient, accessToken, targetDomain, targetDomainRecord, hostIp, stoppingToken);
            logger.LogInformation("Updated DNS A record {RecordName} in {Domain} (ID {RecordId}) from {PreviousIpAddress} to {PublicIpAddress}",
                targetName, targetDomain, targetDomainRecord.Id, targetIp, hostIp);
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
