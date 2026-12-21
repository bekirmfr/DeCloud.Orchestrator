# syntax=docker/dockerfile:1
# ============================================
# Local dev chain image: Anvil + the contract deploy job (TEST ONLY)
#
# One image, two uses in dev/compose.yml:
#   - the "anvil" service runs a throwaway local chain,
#   - the "deploy" job runs deploy.sh against it once per start.
#
# Every tool is pinned and checked against a SHA-256, and nothing is fetched
# at run time:
#   Foundry   GitHub release tarball
#   solc      official static build (hash also listed in binaries.soliditylang.org)
#   OpenZeppelin contracts  npm tarball (hash matches the registry's integrity)
#
# Build context is dev/chain; the escrow source comes in as a named context:
#   docker build --build-context contracts=../../contracts -t decloud-devchain dev/chain
# amd64 only: solc 0.8.24 has no official linux/arm64 build.
# ============================================
FROM ubuntu:24.04

ARG FOUNDRY_VERSION=v1.5.1
ARG FOUNDRY_SHA256=73640b01bd9ed29fdb4965085099371f8cf0dbbec3e2086cf54564efc4dcfe88
ARG SOLC_VERSION=0.8.24
ARG SOLC_SHA256=fb03a29a517452b9f12bcf459ef37d0a543765bb3bbc911e70a87d6a37c30d5f
ARG OZ_VERSION=5.0.2
ARG OZ_SHA256=709a5996fd3fdccc1b3b38c4b87dcafa103b9126b63839f248c4172ba21093fa

ADD --checksum=sha256:${FOUNDRY_SHA256} \
    https://github.com/foundry-rs/foundry/releases/download/${FOUNDRY_VERSION}/foundry_${FOUNDRY_VERSION}_linux_amd64.tar.gz /tmp/foundry.tar.gz
ADD --checksum=sha256:${SOLC_SHA256} \
    https://github.com/ethereum/solidity/releases/download/v${SOLC_VERSION}/solc-static-linux /usr/local/bin/solc
ADD --checksum=sha256:${OZ_SHA256} \
    https://registry.npmjs.org/@openzeppelin/contracts/-/contracts-${OZ_VERSION}.tgz /tmp/oz.tgz

# Layout mirrors the repository, because foundry.toml and deploy.sh use
# relative paths (../../contracts, lib/openzeppelin-contracts/contracts).
COPY --from=contracts . /work/contracts/
COPY . /work/dev/chain/

RUN set -eu; \
    tar -xzf /tmp/foundry.tar.gz -C /usr/local/bin anvil cast forge; \
    chmod 0755 /usr/local/bin/solc; \
    mkdir -p /work/dev/chain/lib/openzeppelin-contracts/contracts; \
    tar -xzf /tmp/oz.tgz -C /work/dev/chain/lib/openzeppelin-contracts/contracts --strip-components=1; \
    rm /tmp/foundry.tar.gz /tmp/oz.tgz; \
    chmod 0755 /work/dev/chain/deploy.sh; \
    cd /work/dev/chain && FOUNDRY_SOLC=/usr/local/bin/solc forge build --offline

# forge uses this solc and never downloads one.
ENV FOUNDRY_SOLC=/usr/local/bin/solc FOUNDRY_OFFLINE=true
WORKDIR /work/dev/chain
EXPOSE 8545
CMD ["anvil", "--host", "0.0.0.0", "--chain-id", "80002", "--block-time", "1"]
