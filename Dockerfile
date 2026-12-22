FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build-env
WORKDIR /app
COPY . ./
RUN dotnet restore DoDdns.csproj
RUN dotnet publish DoDdns.csproj -c Release -o out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build-env /app/out .
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=5m --retries=3 CMD ["./DoDdns", "--health-check"]
ENTRYPOINT ["./DoDdns"]
