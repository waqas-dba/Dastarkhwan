# Dastarkhwan.Web — multi-stage build (.NET 10).
# Build from the repository root:  docker build -t dastarkhwan-web .
# Runtime configuration is injected by environment variables only (see docs/deployment/DEPLOYMENT.md);
# no secret is baked into this image.

# ---- Build stage ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy the source tree (filtered by .dockerignore) and publish only the web host.
# Its project references pull in exactly the module projects it needs, so the test
# projects in Dastarkhwan.slnx are not built into the image.
COPY . .
RUN dotnet publish Dastarkhwan.Web/Dastarkhwan.Web.csproj \
      --configuration Release \
      --output /app/publish \
      /p:UseAppHost=false

# ---- Runtime stage ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# curl is installed only so the container healthcheck can probe GET /health/live.
RUN apt-get update \
 && apt-get install --no-install-recommends -y curl \
 && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish .

# Persistent media root + SPA shell mount point, owned by the non-root
# app user. The compose web-media volume mounts over /app/media and
# inherits this ownership on first use; the SPA dist mounts read-only
# over /app/wwwroot (share-preview shell, D-144).
RUN mkdir -p /app/media /app/wwwroot \
 && chown -R app:app /app/media /app/wwwroot

ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080 \
    Media__StoragePath=/app/media

EXPOSE 8080

# The .NET base images ship a non-root "app" user; never run the host as root.
USER app

ENTRYPOINT ["dotnet", "Dastarkhwan.Web.dll"]
