# DoDdns
Update an existing IPv4 (A) domain record managed by DigitalOcean. DoDdns supports IPv4 exclusively. The DigitalOcean API reference is [here](https://docs.digitalocean.com/reference/api/api-reference/#tag/Domain-Records).

DoDdns compares the host's public IPv4 address to the current A record returned by the DigitalOcean API. This allows updates even when the target hostname cannot be resolved through public DNS or its cached DNS value is outdated.

The target hostname must have exactly one A record. If multiple A records match, DoDdns skips the update and logs an error.

DNS record lookups are limited to ten pages. If DigitalOcean reports additional pages, the check fails and follows the normal retry policy.

The public IP endpoint must use an absolute HTTPS URL and return a publicly routable IPv4 address in dotted-decimal notation. DoDdns rejects invalid endpoint URLs at startup, as well as malformed responses and private, shared, loopback, link-local, documentation, multicast, and other non-public addresses.

HTTP response bodies are limited to 1 KiB for public IP lookups, 1 MiB per page of DNS records, and 64 KiB for DNS record updates. Oversized responses trigger the usual retry behavior. The HTTP request timeout covers reading the response body as well as receiving the response headers.

The updater reuses HTTP connections for up to five minutes, then establishes new connections as needed. This allows long-running instances to pick up DNS changes for the public IP endpoint and DigitalOcean API.

## Configuration Requirements
The following keys need to be set in one of the [C# generic host default configuration providers](https://learn.microsoft.com/en-us/dotnet/core/extensions/generic-host?tabs=appbuilder#host-builder-settings):

| Key                       | Description                                                                                                                                   | Example                   |
| ---                       | ---                                                                                                                                           | ---                       |
| TargetDomain              | The base domain                                                                                                                               | example.com               |
| TargetHostName            | The fully qualified hostname whose existing A record will be updated. Use TargetDomain itself to update the apex record.                      | shop.example.com          |
| DigitalOceanAccessToken   | Your DigitalOcean access token with domain read and update access (Managed from [here](https://cloud.digitalocean.com/account/api/tokens))    | dop_v1_1234567890abcdef   |
| GetPublicIpUrl            | The URL of an HTTPS GET endpoint that returns the machine's public IPv4 address as plain text                                                 | https://v4.api.ipinfo.io/ip |
| UpdatePeriodMinutes       | How often to check that the public IP address of the machine the application is running from matches the domain record                        | 15                        |

All five configuration values are required and validated at startup. Provide the access token without whitespace or a `Bearer` prefix. Use a period as the decimal separator for fractional update intervals (for example, `0.5` for 30 seconds).

After a failed update, DoDdns waits at least the configured polling interval and applies exponential retry backoff, starting at one minute and doubling up to 15 minutes. A valid HTTP `Retry-After` can extend that delay. For HTTP 429 responses without a future `Retry-After`, DoDdns also checks the `ratelimit-reset` header. A successful update resets the backoff. DigitalOcean's [API rate limits](https://docs.digitalocean.com/reference/api/reference/public-apis/#rate-limit) apply per access token, so choose a polling interval appropriate for the number of requests made by all applications sharing that token.

Command-line arguments can override configuration files and environment variables. For example, `dotnet run -- --UpdatePeriodMinutes=5` sets a five-minute update interval. Keep the access token in an environment variable or another secure configuration provider to avoid exposing it in command history or process arguments.

## Health monitoring

The service exposes a JSON health endpoint at `http://127.0.0.1:8080/health`. Set the optional `HealthPort` configuration value to use another port. The endpoint listens on the loopback interface. Running the application outside Docker requires the .NET 10 ASP.NET Core runtime (included with the .NET 10 SDK).

The response reports `status`, `lastCheckUtc`, `lastSuccessfulCheckUtc`, and `consecutiveFailures`. A successful check includes confirming that the existing DNS record already matches the public IP address.

| Status | HTTP status | Meaning |
| --- | --- | --- |
| `starting` | 503 | Waiting for the first completed DNS check. |
| `healthy` | 200 | The most recent check succeeded within the polling interval plus five minutes. |
| `unhealthy` | 503 | The most recent check failed. The existing retry policy remains in effect. |
| `stale` | 503 | A new check has not succeeded within the polling interval plus five minutes. |

Run `dotnet run -- --health-check` to probe an existing instance. The command exits with code 0 for a healthy service and code 1 for an unhealthy or unreachable service. Use the same `HealthPort` value as the running service.

The Docker image probes the endpoint every 30 seconds with a five-minute startup grace period. After three consecutive failed probes, Docker reports the container as unhealthy. View its status using `docker ps` and inspect detailed health status using `docker exec do-ddns ./DoDdns --health-check`. The application continues retrying failed DNS checks and returns to healthy status automatically after recovery. For Docker deployments, set `HealthPort` through the container environment so that both the service and the probe use the same port.

## Running tests

Run `dotnet test` from the repository root with the .NET 10 SDK. After package restore, the tests require no API credentials or external network access. Updater tests simulate HTTP responses, and health integration tests use a loopback HTTP server and launch the health-check command in a separate process.

## Deploying with Docker
Create a docker-compose.yml file in the target directory on your target machine. You can use example-docker-compose.yml as a reference.

The image runs as the built-in non-root .NET user. The example Compose configuration removes all Linux capabilities, prevents privilege escalation, and uses a read-only root filesystem with a writable temporary directory for .NET runtime files. Outbound HTTPS and DNS resolution work with these restrictions.

Build and save an image on you development machine (from project root):
```
$ docker build -t do-ddns .
$ docker save -o do-ddns.tar do-ddns:latest
```

Copy the .tar to the target directory on your remote machine:
```
$ scp do-ddns.tar remoteuser@remotehost:/target/directory
```

Update the target machine (from target directory):
```
$ docker load -i do-ddns.tar
$ docker compose up -d
```
