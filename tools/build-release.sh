#!/usr/bin/env bash
# Builds one release of the Orchestrator: what 'sudo decloud update' installs.
# .github/workflows/release.yml runs it for a pushed tag, tests/installer/run.sh for its test.
#
#   tools/build-release.sh <version> <output folder>
#
# Needs the .NET 8 SDK, Node.js, and DeCloud.Shared beside this repository as
# Decloud.Shared. Leaves decloud-orchestrator-<version>.tar.gz, install.sh and
# manifest.json (the checksums of both; release.yml signs it).
set -euo pipefail

version="${1:?version, such as v1.0.0}"
mkdir -p "${2:?output folder}"
out="$(cd "$2" && pwd)"
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
src="$repo/src/Orchestrator"
shared="$repo/../Decloud.Shared"

if [ -e "$src/appsettings.Production.json" ]; then
    echo "$src/appsettings.Production.json holds a server's settings and must not be in a release" >&2
    exit 1
fi

stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
app="$stage/app"

dotnet publish "$src" --configuration Release --output "$app" \
    -p:Version="${version#v}" -p:UseAppHost=false --verbosity minimal
for f in Orchestrator.dll appsettings.json data-version wwwroot/dist/index.html wwwroot/dist-app/index.html; do
    [ -s "$app/$f" ] || { echo "The build has no $f" >&2; exit 1; }
done

# What the server itself needs, in the folders where tools/deploy-payouts.mjs looks.
server="$app/server"
mkdir -p "$server/tools" "$server/contracts" "$server/src/Orchestrator/wwwroot-next/node_modules/ethers"
install -m 755 "$repo/install.sh" "$repo/cli/decloud" "$server/"
cp "$repo/tools/deploy-payouts.mjs" "$repo/tools/replace-wallet.mjs" "$server/tools/"
cp "$repo/contracts/DeCloudPayouts.bin" "$server/contracts/"
cp "$src/appsettings.json" "$server/src/Orchestrator/"
echo '{}' > "$server/src/Orchestrator/wwwroot-next/package.json"
cp "$src/wwwroot-next/node_modules/ethers/dist/ethers.umd.min.js" "$server/src/Orchestrator/wwwroot-next/node_modules/ethers/index.js"

commit() { git -C "$1" rev-parse HEAD; }
jq -n --arg version "$version" --arg built "$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
    --arg orchestrator "$(commit "$repo")" --arg shared "$(commit "$shared")" \
    '{version: $version, built: $built, orchestrator: $orchestrator, shared: $shared}' > "$app/release.json"

tarball="decloud-orchestrator-$version.tar.gz"
tar -czf "$out/$tarball" --owner=0 --group=0 --numeric-owner -C "$stage" app
install -m 755 "$repo/install.sh" "$out/install.sh"
sha() { sha256sum "$out/$1" | cut -d' ' -f1; }
jq --arg tar "$(sha "$tarball")" --arg tarball "$tarball" --arg installer "$(sha install.sh)" \
    '. + {sha256: {($tarball): $tar, "install.sh": $installer}}' "$app/release.json" > "$out/manifest.json"
cat "$out/manifest.json"
