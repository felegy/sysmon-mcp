# syntax=docker/dockerfile:1

# Kairos run:// bundle image: run.sh installs the payload into /usr/local (the one persistent, writable tree on an
# immutable Kairos).
# Build from the repo root:  docker build -f deploy/kairos-bundle/Dockerfile -t sysmon-mcp-bundle .

# Build stage: KEEP IDENTICAL to the build stage of the root Dockerfile (instruction for instruction), so the
# BuildKit cache is shared between the two images. Change both together.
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

# The hook configs, with an explicit 0755 directory: COPY --chmod would give the implicitly created directory the file mode
# (0644), which an unprivileged extraction (check.sh) could not enter.
FROM build AS hooks
COPY deploy/hooks/claude-managed-settings.json deploy/hooks/copilot-policy.json /hooks-src/
RUN install -d -m 0755 /hooks \
    && install -m 0644 /hooks-src/claude-managed-settings.json /hooks-src/copilot-policy.json /hooks/

# Bundle (run:// type): kairos-agent extracts the image into a temp dir and runs /run.sh there on the host, so the
# image needs no OS and directory modes do not matter. Exactly five files: the installer, the binary, the yip
# file and the two hook configs (installed only; the yip file copies them into /etc when SYSMON_HOOKS=1). The .dbg symbol file stays in the build stage.
FROM scratch AS bundle
LABEL org.opencontainers.image.title="sysmon-mcp-bundle" \
      org.opencontainers.image.description="Kairos run:// bundle for sysmon-mcp: the binary and a yip file that installs and starts the systemd service" \
      org.opencontainers.image.source="https://github.com/felegy/sysmon-mcp" \
      org.opencontainers.image.licenses="MIT"
COPY --chmod=0755 deploy/kairos-bundle/run.sh /run.sh
COPY --from=build --chmod=0755 /app/publish/sysmon-mcp /payload/sysmon-mcp
COPY --chmod=0644 deploy/kairos-bundle/90_sysmon-mcp.yaml /payload/90_sysmon-mcp.yaml
COPY --from=hooks /hooks /payload/hooks
