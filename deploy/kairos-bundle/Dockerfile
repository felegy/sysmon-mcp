# syntax=docker/dockerfile:1

# Kairos run:// bundle image: run.sh installs the payload into /usr/local (the one persistent, writable tree on an
# immutable Kairos).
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

# Bundle (run:// type): kairos-agent extracts the image into a temp dir and runs /run.sh there on the host, so the
# image needs no OS and directory modes do not matter. Exactly three files: the installer, the binary and the yip
# file. The .dbg symbol file stays in the build stage.
FROM scratch AS bundle
LABEL org.opencontainers.image.title="sysmon-mcp-bundle" \
      org.opencontainers.image.description="Kairos run:// bundle for sysmon-mcp: the binary and a yip file that installs and starts the systemd service" \
      org.opencontainers.image.source="https://github.com/felegy/sysmon-mcp" \
      org.opencontainers.image.licenses="MIT"
COPY --chmod=0755 deploy/kairos-bundle/run.sh /run.sh
COPY --from=build --chmod=0755 /app/publish/sysmon-mcp /payload/sysmon-mcp
COPY --chmod=0644 deploy/kairos-bundle/90_sysmon-mcp.yaml /payload/90_sysmon-mcp.yaml
