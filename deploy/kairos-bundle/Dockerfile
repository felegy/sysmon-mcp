# syntax=docker/dockerfile:1

# Kairos bundle image: only /usr/local paths (the one persistent, writable tree on an immutable Kairos).
# Build from the repo root:  docker build -f deploy/kairos-bundle/Dockerfile -t sysmon-mcp-bundle .

# Build stage: KEEP IDENTICAL to the build stage of the root Dockerfile (instruction for instruction), so the
# BuildKit cache is shared between the two images. Change both together.
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble-aot AS build
ARG TARGETARCH
WORKDIR /src

# Restore inputs first, so this layer is cached until a package or a build setting changes.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/SysMon/SysMon.csproj src/SysMon/
RUN RID="linux-$( [ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64 )" \
    && dotnet restore src/SysMon/SysMon.csproj -r "$RID"

# Only src/SysMon is published; the test project is not part of the image build.
COPY src/ src/
RUN RID="linux-$( [ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64 )" \
    && dotnet publish src/SysMon/SysMon.csproj -c Release -r "$RID" --no-restore -o /app/publish

# Assemble stage: lays out the two files with explicit directory modes (COPY --chmod=0644 into a missing
# directory would give the directory 0644 too, and Kairos extracts the image onto /).
FROM build AS assemble
RUN mkdir -p /out/usr/local/bin /out/usr/local/cloud-config
RUN install -m 0755 /app/publish/sysmon-mcp /out/usr/local/bin/sysmon-mcp
COPY --chmod=0644 deploy/kairos-bundle/90_sysmon-mcp.yaml /out/usr/local/cloud-config/

# Bundle: exactly two files, the binary and the yip file. The .dbg symbol file stays in the build stage.
FROM scratch AS bundle
LABEL org.opencontainers.image.title="sysmon-mcp-bundle" \
      org.opencontainers.image.description="Kairos bundle for sysmon-mcp: the binary and a yip file that installs and starts the systemd service" \
      org.opencontainers.image.source="https://github.com/felegy/sysmon-mcp" \
      org.opencontainers.image.licenses="MIT"
COPY --from=assemble /out/ /
