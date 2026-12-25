# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source

# Restore is cached until project dependencies change.
COPY Directory.Build.props ./
COPY src/Vyatgu.Time.Core/Vyatgu.Time.Core.csproj src/Vyatgu.Time.Core/
COPY src/Vyatgu.Time.Infrastructure/Vyatgu.Time.Infrastructure.csproj src/Vyatgu.Time.Infrastructure/
COPY src/Vyatgu.Time.Api/Vyatgu.Time.Api.csproj src/Vyatgu.Time.Api/
RUN dotnet restore src/Vyatgu.Time.Api/Vyatgu.Time.Api.csproj

COPY src/ ./src/
RUN dotnet publish src/Vyatgu.Time.Api/Vyatgu.Time.Api.csproj \
    --configuration Release --no-restore --output /app/publish \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# curl is used by the container health check; no tools are needed on the host.
RUN apt-get update \
    && apt-get install --yes --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/data \
    && chown "$APP_UID" /app/data

# MAX API uses Russian Trusted CA. The public root is vendored from the official
# source over validated HTTPS and pinned by SHA-256; TLS verification stays enabled.
COPY certificates/russian-trusted-root-ca.crt /usr/local/share/ca-certificates/vyatgu-time-russian-trusted-root-ca.crt
RUN printf '%s\n' '936a43fea6e8e525bcc0f81acd9c3d21b4fc4b9b68acea7906d698005afc6504  /usr/local/share/ca-certificates/vyatgu-time-russian-trusted-root-ca.crt' \
    | sha256sum --check --status \
    && update-ca-certificates

COPY --from=build /app/publish/ ./
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Storage__Path=/app/data/vyatgu-time.db
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl --fail --silent --show-error http://127.0.0.1:8080/health || exit 1
ENTRYPOINT ["dotnet", "Vyatgu.Time.Api.dll"]
