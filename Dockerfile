# syntax=docker/dockerfile:1

# Build stage: Ubuntu 24.04 (noble) SDK with the Native AOT toolchain (clang, zlib) preinstalled.
# Pinned by version and digest. The SDK version must be the one in global.json: docs/development.md#sdk-version
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble-aot@sha256:216d5992f86bf6adbe3c635ccce4532d4adba091d138d318abc90ee2ad36950c AS build
ARG TARGETARCH
WORKDIR /src

# Restore inputs first, so this layer is cached until a package or a build setting changes. Not "restore -r": it replaces the
# RuntimeIdentifiers of the project, and the lock file then does not match (NU1004).
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/SysMon/SysMon.csproj src/SysMon/PackageDownloads.targets src/SysMon/packages.lock.json src/SysMon/
RUN RID="linux-$( [ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64 )" \
    && dotnet restore src/SysMon/SysMon.csproj --locked-mode -p:RuntimeIdentifier="$RID" -p:_IsPublishing=true

# Only src/SysMon is published; the test project is not part of the image build.
COPY src/ src/
# The build context has no .git, so the SDK cannot derive the commit: CI passes it (--build-arg SOURCE_REVISION=<sha>) and
# --version then prints <version>+<sha>. Declared here, after restore, so a new commit does not invalidate the restore cache.
# Empty (the default) leaves SourceRevisionId unset: the bare version.
ARG SOURCE_REVISION=
RUN RID="linux-$( [ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64 )" \
    && dotnet publish src/SysMon/SysMon.csproj -c Release -r "$RID" --no-restore -o /app/publish \
       ${SOURCE_REVISION:+-p:SourceRevisionId="$SOURCE_REVISION"}

# Final stage: chiseled Ubuntu 24.04 with only what a Native AOT binary needs (no shell, no package manager).
# There is no "-aot" runtime-deps tag for .NET 10; the plain chiseled tag is the AOT base.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0.16-noble-chiseled@sha256:60f122b04983d628ade272415da828786a987d929162c9e73c7e7baf6a8c2871 AS final
LABEL org.opencontainers.image.title="sysmon-mcp" \
      org.opencontainers.image.description="Read-only system health MCP server (stdio, HTTP over TCP or Unix socket)" \
      org.opencontainers.image.source="https://github.com/felegy/sysmon-mcp" \
      org.opencontainers.image.licenses="MIT"
WORKDIR /app
# Only the binary: the .dbg symbol files stay in the build stage.
COPY --from=build /app/publish/sysmon-mcp .
# The chiseled image ships a non-root 'app' user and exports its uid as $APP_UID; USER needs a literal here.
USER $APP_UID

# HTTP is opt-in: run with -e SYSMON_LISTEN=tcp://0.0.0.0:8765 and publish the port on loopback only
# (-p 127.0.0.1:8765:8765). The default (no CMD, no SYSMON_LISTEN) is MCP over stdio: docker run -i.
EXPOSE 8765

# No HEALTHCHECK on purpose: `sysmon-mcp --check` exits non-zero when the host is critical, which would
# mark a perfectly working container unhealthy. The container reports the host it runs on, not itself.
ENTRYPOINT ["/app/sysmon-mcp"]
