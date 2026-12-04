# ── SharpCoreDB Server ──
# Multi-stage build for .NET 11 production container
# Image: ghcr.io/mpcoredeveloper/sharpcoredb-server

# ── Stage 1: Build ──
# The image's own .NET 11 SDK is used on purpose: global.json is deliberately NOT copied in, so the
# repo's SDK pin can never fail the container build on a missing SDK. `sdk:11.0` / `aspnet:11.0` resolve
# to the GA images since 2026-11-10 and carry the runtime that .NET 11 Runtime Async compiles against.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build

# The released version, passed by .github/workflows/docker-publish.yml. `dev` is the honest default for
# a local build: the previous hardcoded `ARG VERSION=2.1.4` labelled every image built without the
# argument with a version that had been superseded three releases earlier (2.1.4 → 2.3.1).
ARG VERSION=dev
WORKDIR /src

# Copy solution-level files first for layer caching. Directory.Build.targets is not optional: it carries
# the repository's .NET 11 Runtime Async switch (Features=runtime-async=on for every net11.0 project), so
# leaving it out of the build context compiled the server in this image differently from the packages
# and from CI.
COPY Directory.Build.props Directory.Build.targets Directory.Packages.props* ./
COPY *.sln ./

# Copy project files (restore layer)
COPY src/SharpCoreDB/SharpCoreDB.csproj src/SharpCoreDB/
COPY src/SharpCoreDB.Server/SharpCoreDB.Server.csproj src/SharpCoreDB.Server/
COPY src/SharpCoreDB.Server.Core/SharpCoreDB.Server.Core.csproj src/SharpCoreDB.Server.Core/
COPY src/SharpCoreDB.Server.Protocol/SharpCoreDB.Server.Protocol.csproj src/SharpCoreDB.Server.Protocol/
COPY src/SharpCoreDB.Client/SharpCoreDB.Client.csproj src/SharpCoreDB.Client/
COPY src/SharpCoreDB.Client.Protocol/SharpCoreDB.Client.Protocol.csproj src/SharpCoreDB.Client.Protocol/
COPY src/SharpCoreDB.Analytics/SharpCoreDB.Analytics.csproj src/SharpCoreDB.Analytics/
COPY src/SharpCoreDB.VectorSearch/SharpCoreDB.VectorSearch.csproj src/SharpCoreDB.VectorSearch/
COPY src/SharpCoreDB.Graph/SharpCoreDB.Graph.csproj src/SharpCoreDB.Graph/
COPY src/SharpCoreDB.Distributed/SharpCoreDB.Distributed.csproj src/SharpCoreDB.Distributed/
COPY src/SharpCoreDB.EventSourcing/SharpCoreDB.EventSourcing.csproj src/SharpCoreDB.EventSourcing/
COPY src/SharpCoreDB.EntityFrameworkCore/SharpCoreDB.EntityFrameworkCore.csproj src/SharpCoreDB.EntityFrameworkCore/
COPY src/SharpCoreDB.Provider.Sync/SharpCoreDB.Provider.Sync.csproj src/SharpCoreDB.Provider.Sync/
COPY src/SharpCoreDB.Data.Provider/SharpCoreDB.Data.Provider.csproj src/SharpCoreDB.Data.Provider/

# Release identity comes from the project file — the one place a released version is declared. This runs
# before the restore on purpose: a version that does not match the code must fail in seconds, not after a
# full build. The value the build actually produces is written into the image (.project-version) further
# down, so an image can never be tagged with a version its code does not carry.
RUN declared="$(dotnet msbuild src/SharpCoreDB.Server/SharpCoreDB.Server.csproj \
          -getProperty:Version | tr -d '\r' | tail -n 1 | tr -d '[:space:]')" \
    && if [ -z "$declared" ]; then \
         echo "ERROR: src/SharpCoreDB.Server/SharpCoreDB.Server.csproj declares no <Version>." >&2; \
         exit 1; \
       fi \
    && if [ "$VERSION" != "dev" ] && [ "$VERSION" != "$declared" ]; then \
         echo "ERROR: image version '$VERSION' does not match the project version '$declared'." >&2; \
         echo "       Publish the version SharpCoreDB.Server.csproj declares, or bump it first." >&2; \
         exit 1; \
       fi \
    && echo "SharpCoreDB.Server project version: $declared (image version label: $VERSION)" \
    && printf '%s\n' "$declared" > /src/.project-version

RUN dotnet restore src/SharpCoreDB.Server/SharpCoreDB.Server.csproj

# Copy source and publish
COPY src/ src/
RUN dotnet publish src/SharpCoreDB.Server/SharpCoreDB.Server.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# The version the build verified above travels with the code, so `cat /app/.project-version` in a running
# container answers which source version the image was built from — even for a local build labelled `dev`.
RUN cp /src/.project-version /app/publish/.project-version

# ── Stage 2: Runtime ──
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
# Must match src/SharpCoreDB.Server/SharpCoreDB.Server.csproj; the build stage above fails if it does not.
ARG VERSION=dev
WORKDIR /app

# Install runtime dependencies for health checks
RUN apt-get update && \
    apt-get install -y --no-install-recommends curl && \
    rm -rf /var/lib/apt/lists/*

# Labels
LABEL maintainer="MPCoreDeveloper" \
      org.opencontainers.image.title="SharpCoreDB Server" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.description="SharpCoreDB network database server (gRPC + HTTPS)" \
      org.opencontainers.image.source="https://github.com/MPCoreDeveloper/SharpCoreDB"

# Create non-root user
RUN if getent group 1000 >/dev/null; then \
      group_name=$(getent group 1000 | cut -d: -f1); \
    else \
      groupadd --gid 1000 sharpcoredb; \
      group_name=sharpcoredb; \
    fi && \
    if getent passwd 1000 >/dev/null; then \
      user_name=$(getent passwd 1000 | cut -d: -f1); \
    else \
      useradd --uid 1000 --gid "$group_name" --shell /bin/false sharpcoredb; \
      user_name=sharpcoredb; \
    fi && \
    mkdir -p /app/data/system /app/data/user /app/logs /app/certs /app/secrets && \
    chown -R "$user_name":"$group_name" /app

# Copy published application
COPY --from=build /app/publish .

# Environment variables (overridable)
ENV ASPNETCORE_URLS="https://+:5001;https://+:8443" \
    ASPNETCORE_ENVIRONMENT="Production" \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_gcServer=1

# Expose gRPC (5001) and HTTPS API (8443) ports. 5433 is the PostgreSQL-wire binary protocol listener, which
# ServerConfiguration enables by default (EnableBinaryProtocol, BinaryProtocolPort = 5433) — leaving it out
# of EXPOSE hid a working endpoint from anyone reading the image, so publishing it needed a guess.
EXPOSE 5001 8443 5433

# Health check
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD curl -fsk https://localhost:8443/health || exit 1

# Run as non-root
USER 1000:1000

ENTRYPOINT ["dotnet", "sharpcoredb-server.dll"]
