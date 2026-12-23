# DoDdns
Update an existing IPv4 (A) domain record managed by DigitalOcean. DoDdns supports IPv4 exclusively. The DigitalOcean API reference is [here](https://docs.digitalocean.com/reference/api/api-reference/#tag/Domain-Records).

DoDdns compares the host's public IPv4 address to the current A record returned by the DigitalOcean API. It requests records filtered by type `A` and the fully qualified target hostname. This allows updates even when the target hostname cannot be resolved through public DNS or its cached DNS value is outdated. When the addresses differ, DoDdns sends a PATCH request containing only the new IPv4 address.

The target hostname must have exactly one A record with a valid, positive integer record ID. If no A record matches, multiple records match, or the matching record has an invalid ID, DoDdns fails the check, skips the update, and logs an error.

DNS record lookups request up to 200 records per page and are limited to ten pages. If DigitalOcean reports additional pages, the check fails and follows the normal retry policy.

The public IP endpoint must use an absolute HTTPS URL and return a publicly routable IPv4 address in dotted-decimal notation. DoDdns rejects invalid endpoint URLs at startup, as well as malformed responses and private, shared, loopback, link-local, documentation, multicast, and other non-public addresses.

HTTP response bodies are limited to 1 KiB for public IP lookups, 1 MiB per page of DNS records, and 64 KiB for DNS record updates. Oversized responses trigger the usual retry behavior. The HTTP request timeout covers reading the response body as well as receiving the response headers.

The updater reuses HTTP connections for up to five minutes, then establishes new connections as needed. This allows long-running instances to pick up DNS changes for the public IP endpoint and DigitalOcean API.

## Configuration Requirements
Configure the following keys through a supported [.NET configuration provider](https://learn.microsoft.com/en-us/dotnet/core/extensions/generic-host?tabs=appbuilder#host-builder-settings).

| Key                       | Description                                                                                                                                   | Example                   |
| ---                       | ---                                                                                                                                           | ---                       |
| TargetDomain              | The base domain                                                                                                                               | example.com               |
| TargetHostName            | The fully qualified hostname whose existing A record will be updated. Use TargetDomain itself to update the apex record.                      | shop.example.com          |
| DigitalOceanAccessToken   | Your DigitalOcean access token with domain read and update access (Managed from [here](https://cloud.digitalocean.com/account/api/tokens))    | dop_v1_1234567890abcdef   |
| GetPublicIpUrl            | The URL of an HTTPS GET endpoint that returns the machine's public IPv4 address as plain text                                                 | https://v4.api.ipinfo.io/ip |
| UpdatePeriodMinutes       | How often to check that the public IP address of the machine the application is running from matches the domain record                        | 15                        |
| HealthPort                | Optional loopback HTTP health endpoint port, between 1 and 65535. Defaults to 8080.                                                            | 8080                      |

The five updater configuration values are required when running the service. `HealthPort` is optional. All configured values are validated at startup. `TargetHostName` must be the base domain or a subdomain of `TargetDomain`. DNS names are normalized to lowercase ASCII, with a trailing dot removed. Provide the access token without whitespace or a `Bearer` prefix. The polling interval must be at least one millisecond and at most 4,294,967,294 milliseconds (approximately 49.7 days), expressed in minutes. Use a period as the decimal separator for fractional update intervals (for example, `0.5` for 30 seconds).

DoDdns performs its first check immediately at startup. After a successful check, the polling interval is measured from the start of that check. If the check takes longer than the interval, the next check starts immediately.

After a failed check, DoDdns waits for the greater of the configured polling interval and the exponential retry backoff, which starts at one minute and doubles up to 15 minutes. A valid HTTP `Retry-After` can extend that delay. For HTTP 429 responses without a future `Retry-After`, DoDdns also checks the `ratelimit-reset` header. A successful check resets the backoff. DigitalOcean's [API rate limits](https://docs.digitalocean.com/reference/api/reference/public-apis/#rate-limit) apply per access token, so choose a polling interval appropriate for the number of requests made by all applications sharing that token.

Command-line arguments can override configuration files and environment variables. For example, `dotnet run -- --UpdatePeriodMinutes=5` sets a five-minute update interval. Keep the access token in an environment variable or another secure configuration provider to avoid exposing it in command history or process arguments.

The service uses .NET structured console logging. Successful checks and DNS updates are logged at Information level, attempted updates at Debug level, and failures with the retry delay at Error level. Logging levels can be configured through the standard `Logging:LogLevel` configuration settings.

## Health monitoring

The service exposes a JSON health endpoint at `http://127.0.0.1:8080/health`. Set the optional `HealthPort` configuration value to use another port. The endpoint binds exclusively to the IPv4 loopback interface. ASP.NET Core hosting URL and port settings and Kestrel configuration are ignored for endpoint binding. Running the application outside Docker requires the .NET 10 ASP.NET Core runtime (included with the .NET 10 SDK).

The response reports `status`, `lastCheckUtc`, `lastSuccessfulCheckUtc`, and `consecutiveFailures`. The timestamps are UTC and are `null` until the corresponding check has completed. Consecutive failures reset to zero after a successful check. A successful check includes confirming that the existing DNS record already matches the public IP address.

| Status | HTTP status | Meaning |
| --- | --- | --- |
| `starting` | 503 | Waiting for the first completed DNS check. |
| `healthy` | 200 | The most recent check succeeded within the polling interval plus five minutes. |
| `unhealthy` | 503 | The most recent check failed. The existing retry policy remains in effect. |
| `stale` | 503 | The most recent check succeeded, but more than the polling interval plus five minutes have elapsed since that success. |

Run `dotnet run -- --health-check` to probe an existing instance. The command prints the HTTP status and response body when available. It exits with code 0 when the probe successfully reads an HTTP 200 response, or code 1 for other HTTP statuses, connection failures, timeouts, or oversized responses. It uses a five-second timeout and a 4 KiB response body limit. The probe requires only the same `HealthPort` value as the running service. For example, `dotnet run -- --health-check --HealthPort=9090` probes port 9090.

The Docker image configures a 30-second health-check interval, a five-minute startup grace period, a ten-second timeout, and three consecutive failed probes before Docker reports the container as unhealthy. View its status using `docker ps` and inspect detailed health status using `docker exec do-ddns ./DoDdns --health-check`. The application continues retrying failed DNS checks and returns to healthy status automatically after recovery. For Docker deployments, set `HealthPort` through the container environment so that both the service and the probe use the same port.

## Running tests

Run `dotnet test` from the repository root with the .NET 10 SDK. After package restore, the tests require no API credentials or external network access. Updater tests simulate HTTP responses, and health integration tests use a loopback HTTP server and launch the health-check command in a separate process.

## Deploying with Docker
Create a `docker-compose.yml` file in the target directory on your target machine. You can use [example-docker-compose.yml](example-docker-compose.yml) as a reference. Local `appsettings` JSON files, `.env` files, Compose configuration, and `secrets/` directories are excluded from the Docker build context by `.dockerignore`.

The image runs as the built-in non-root .NET user. The example Compose configuration removes all Linux capabilities, prevents privilege escalation, and uses a read-only root filesystem with a writable temporary directory for .NET runtime files. Outbound HTTPS and DNS resolution work with these restrictions.

Build and save an image on your development machine from the project root.
```
$ docker build -t do-ddns .
$ docker save -o do-ddns.tar do-ddns:latest
```

Copy the `.tar` to the target directory on your remote machine.
```
$ scp do-ddns.tar remoteuser@remotehost:/target/directory
```

Update the target machine from the target directory.
```
$ docker load -i do-ddns.tar
$ docker compose up -d
```
