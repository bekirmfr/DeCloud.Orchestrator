# syntax=docker/dockerfile:1
# ============================================
# DeCloud Orchestrator image
#
# DeCloud.Shared is a sibling repository, not part of this one. The project file
# references it as ../../../Decloud.Shared, so the image recreates that layout:
#
#   /src/DeCloud.Orchestrator/src/Orchestrator/Orchestrator.csproj
#   /src/Decloud.Shared/DeCloud.Shared.csproj
#
# Shared comes in through a named build context called "shared":
#
#   docker build --build-context shared=../Decloud.Shared -t decloud-orchestrator .
#
# (dev/compose.yml passes it the same way.)
# ============================================

# ============================================
# Stage 1: build (.NET + both frontends)
# ============================================
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# Release builds run `npm ci && npm run build` for wwwroot and wwwroot-next
# (see the BuildFrontend targets in Orchestrator.csproj), so the build stage
# needs Node. Pinned version, checked against a pinned SHA-256.
ARG NODE_VERSION=24.24.0
ARG NODE_SHA256_X64=dde10a3a9dc4b3a942ecd0aef322dd9ed3ad869eebe7988cfba8101efd6ea937
ARG NODE_SHA256_ARM64=b6f6681e3560e4d61ffbcd6686e25640624276f4b6b28015647bbeee0fb9a5a8
RUN set -eux; \
    case "$(dpkg --print-architecture)" in \
      amd64) arch=x64;   sha="$NODE_SHA256_X64" ;; \
      arm64) arch=arm64; sha="$NODE_SHA256_ARM64" ;; \
      *) echo "unsupported architecture"; exit 1 ;; \
    esac; \
    tarball="node-v${NODE_VERSION}-linux-${arch}.tar.gz"; \
    curl -fsSLo "/tmp/${tarball}" "https://nodejs.org/dist/v${NODE_VERSION}/${tarball}"; \
    echo "${sha}  /tmp/${tarball}" | sha256sum -c -; \
    tar -xzf "/tmp/${tarball}" -C /usr/local --strip-components=1 --no-same-owner; \
    rm "/tmp/${tarball}"; \
    node --version; npm --version

WORKDIR /src

# Shared sources. A .dockerignore does not filter a named context, so drop any
# bin/obj a local IDE build left there (they hold host-specific paths).
COPY --from=shared . Decloud.Shared/
RUN rm -rf Decloud.Shared/bin Decloud.Shared/obj Decloud.Shared/.git

# Restore before copying sources, so package restore is cached independently.
COPY src/Orchestrator/Orchestrator.csproj DeCloud.Orchestrator/src/Orchestrator/
RUN dotnet restore DeCloud.Orchestrator/src/Orchestrator/Orchestrator.csproj

# Sources. contracts/ is needed because the escrow ABI is an embedded resource.
COPY contracts/ DeCloud.Orchestrator/contracts/
COPY src/Orchestrator/ DeCloud.Orchestrator/src/Orchestrator/

WORKDIR /src/DeCloud.Orchestrator/src/Orchestrator
RUN dotnet publish -c Release -o /app/publish /p:UseAppHost=false

# ============================================
# Stage 2: runtime
# ============================================
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

# cosign is required by BinaryReleaseResolver to verify system VM binary manifests.
# Pinned to the same version used in CI and the node agent install.sh, and checked
# against the SHA-256 from the release's cosign_checksums.txt. ADD fetches it
# directly, so the image needs no package manager or curl.
ARG TARGETARCH
ARG COSIGN_VERSION=v2.4.1
ARG COSIGN_SHA256_AMD64=8b24b946dd5809c6bd93de08033bcf6bc0ed7d336b7785787c080f574b89249b
ARG COSIGN_SHA256_ARM64=3b2e2e3854d0356c45fe6607047526ccd04742d20bd44afb5be91fa2a6e7cb4a
ADD https://github.com/sigstore/cosign/releases/download/${COSIGN_VERSION}/cosign-linux-${TARGETARCH} /usr/local/bin/cosign
RUN set -eu; \
    case "${TARGETARCH}" in \
      amd64) sha="${COSIGN_SHA256_AMD64}" ;; \
      arm64) sha="${COSIGN_SHA256_ARM64}" ;; \
      *) echo "unsupported architecture ${TARGETARCH}"; exit 1 ;; \
    esac; \
    echo "${sha}  /usr/local/bin/cosign" | sha256sum -c -; \
    chmod 0755 /usr/local/bin/cosign

# Non-root user
RUN groupadd -r orchestrator && useradd -r -g orchestrator orchestrator

COPY --from=build /app/publish .

ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_URLS=http://+:5000

EXPOSE 5000

USER orchestrator
ENTRYPOINT ["dotnet", "Orchestrator.dll"]
