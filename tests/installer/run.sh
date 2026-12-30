#!/usr/bin/env bash
# Tests install.sh and the decloud command on a throwaway server: a container with systemd,
# a MongoDB beside it, and test releases from a local web server.
#
#   tests/installer/run.sh [release folder]
#
# The folder is what tools/build-release.sh made; without it, the test builds one first.
# The other releases are copies of that one with small changes. Three things are different
# from the real thing: where releases come from, how long to wait for a healthy
# Orchestrator, and cosign, which is a stand-in (see cosign beside this file).
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
work="$(mktemp -d)"
name="decloud-installer-test"

cleanup() {
    docker rm -f "$name" "$name-mongo" > /dev/null 2>&1 || true
    docker network rm "$name" > /dev/null 2>&1 || true
    rm -rf "$work"
}
trap cleanup EXIT
docker rm -f "$name" "$name-mongo" > /dev/null 2>&1 || true
docker network rm "$name" > /dev/null 2>&1 || true

step() { echo; echo "── $*"; }
fail() {
    echo "FAILED: $*" >&2
    docker exec "$name" journalctl -u decloud-orchestrator -n 30 --no-pager -o cat 2>/dev/null >&2 || true
    exit 1
}
on() { docker exec "$name" "$@"; }
sh_on() { docker exec "$name" bash -c "$1"; }
# Runs a command that must work (or, with 'refused', must fail) and keeps what it said.
works()   { out="$("$@" 2>&1)" || { echo "$out"; fail "should work: $*"; }; }
refused() { ! out="$("$@" 2>&1)" || { echo "$out"; fail "should fail: $*"; }; }
says()    { grep -qF -- "$1" <<< "$out" || { echo "$out"; fail "should say: $1"; }; }
runs()    {
    [ "$(on readlink /opt/decloud/publish)" = "publish.$1" ] || fail "$1 should run, not $(on readlink /opt/decloud/publish)"
    [ "$(on curl -fsS http://localhost:5050/health)" = Healthy ] || fail "$1 should be healthy"
}

# ── The help needs no server ────────────────────────────────────────────────
step "Every command has a help page with an example"
for c in $(sed -n 's/^COMMANDS="\(.*\)"$/\1/p' "$repo/cli/decloud"); do
    out="$("$repo/cli/decloud" help "$c")" || fail "no help for $c"
    says "Example"
    says "decloud $c"
    [ "$c" = help ] || [ "$out" = "$("$repo/cli/decloud" "$c" --help)" ] || fail "'$c --help' differs from 'help $c'"
    out="$("$repo/cli/decloud" help)"; says "  $c "
done
refused "$repo/cli/decloud" updaet
says "Did you mean 'update'?"

# ── Test releases ───────────────────────────────────────────────────────────
step "Making test releases"
built="${1:-}"
if [ -z "$built" ]; then
    built="$work/built"
    "$repo/tools/build-release.sh" v9.0.0 "$built" > "$work/build.log" 2>&1 || { tail -40 "$work/build.log"; exit 1; }
fi
mkdir -p "$work/base" "$work/www"
tar -xzf "$built"/decloud-orchestrator-*.tar.gz -C "$work/base"
server="$work/base/app/server"
cosign_sha="$(sha256sum "$here/cosign" | cut -d' ' -f1)"
sed -i -E "s|^RELEASES_URL=.*|RELEASES_URL=http://localhost:8000/releases|
    s|^(COSIGN_SHA256_[A-Z0-9]+)=.*|\1=$cosign_sha|" "$server/install.sh"
sed -i -E 's|^RELEASES_API=.*|RELEASES_API=http://localhost:8000/api|; s|^HEALTH_SECONDS=.*|HEALTH_SECONDS=20|' "$server/decloud"
[ "$(grep -c "localhost:8000\|$cosign_sha" "$server/install.sh")" = 3 ] || fail "install.sh has changed; so must this test"

signed_by="https://github.com/bekirmfr/DeCloud.Orchestrator/.github/workflows/release.yml@refs/tags"
make_release() {   # version, command that changes the copy (runs in its app folder)
    local dir="$work/www/releases/download/$1" app="$work/make/app"
    rm -rf "$work/make"; mkdir -p "$dir" "$work/make"
    cp -rl "$work/base/app" "$app"
    ( cd "$app" && jq --arg v "$1" '.version = $v' release.json > new && mv new release.json && eval "${2:-true}" )
    tar -cf - -C "$work/make" app | gzip -1 > "$dir/decloud-orchestrator-$1.tar.gz"
    jq --arg v "$1" --arg sha "$(sha256sum "$dir/decloud-orchestrator-$1.tar.gz" | cut -d' ' -f1)" \
        '. + {sha256: {("decloud-orchestrator-" + $v + ".tar.gz"): $sha}}' "$app/release.json" > "$dir/manifest.json"
    echo "$signed_by/$1 $(sha256sum < "$dir/manifest.json")" > "$dir/manifest.json.sig"
    echo certificate > "$dir/manifest.json.pem"
}
make_release v1.0.0
make_release v1.1.0
make_release v1.2.0 'rm data-version; echo 2 > data-version'          # rewrites the data
make_release v1.3.0 'rm Orchestrator.dll; echo broken > Orchestrator.dll; rm data-version; echo 2 > data-version'
make_release v1.4.0-rc1 'rm data-version; echo 2 > data-version'
make_release v1.5.0; sed -i 's/v1.5.0/v1.4.9/' "$work/www/releases/download/v1.5.0/manifest.json.sig"   # signed as another version
make_release v1.6.0; echo x >> "$work/www/releases/download/v1.6.0/decloud-orchestrator-v1.6.0.tar.gz"  # changed after signing
newest() { echo "$1" > "$work/www/NEWEST"; }
newest v1.0.0

# ── The server ──────────────────────────────────────────────────────────────
step "Starting the server"
docker build -q --network host -t "$name" "$here" > /dev/null
docker network create "$name" > /dev/null
docker run -d --name "$name-mongo" --network "$name" --network-alias mongo --tmpfs /data/db mongo:7 > /dev/null
docker run -d --name "$name" --network "$name" --privileged --cgroupns=private \
    --tmpfs /run --tmpfs /tmp -v "$work/www:/www:ro" -v "$here:/test:ro" "$name" > /dev/null
docker exec -d "$name" python3 /test/releases.py /www
until on curl -fsS -o /dev/null http://localhost:8000/NEWEST 2>/dev/null; do sleep 0.5; done
docker cp -q "$server/install.sh" "$name:/root/install.sh"
docker exec -i "$name" bash -c "cat > /root/install.env" <<'SETTINGS'
MONGODB_URI="mongodb://mongo:27017/DeCloud"
ORCHESTRATOR_WALLET_ADDRESS="0x1111111111111111111111111111111111111111"
ORCHESTRATOR_PRIVATE_KEY="0x2222222222222222222222222222222222222222222222222222222222222222"
BLOCKCHAIN_CHAIN_ID="80002"
BLOCKCHAIN_RPC_URL="http://user:secretpart@localhost:1/secretpart"
USDC_TOKEN_ADDRESS="0x3333333333333333333333333333333333333333"
CLOUDFLARE_TOKEN="secretpart"
GITHUB_CLIENT_ID="github-id"
GITHUB_CLIENT_SECRET="secretpart"
SETTINGS

step "Refuses a machine that is a node, and a wrong signature or file"
on touch /etc/systemd/system/decloud-node-agent.service
refused on bash /root/install.sh --yes --env-file /root/install.env; says "is a DeCloud node"
on rm /etc/systemd/system/decloud-node-agent.service
refused on bash /root/install.sh --yes --env-file /root/install.env --release v1.5.0; says "signature of v1.5.0 is not right"
refused on bash /root/install.sh --yes --env-file /root/install.env --release v1.6.0; says "not what was signed"
refused sh_on "ls -d /opt/decloud/publish* /etc/decloud/orchestrator.env"
[ -z "$(on ls -A /opt/decloud)" ] || fail "a refused release left something behind"

step "Installs over a server from before there were releases, and keeps its settings"
sh_on "mkdir -p /opt/decloud/publish /etc/decloud
    echo '{\"Urls\":\"http://0.0.0.0:5050\",\"CentralIngress\":{\"Enabled\":false,\"OrchestratorDomain\":\"old.example.com\",\"AcmeEmail\":\"me@example.com\"},\"WireGuard\":{\"Enabled\":true}}' > /opt/decloud/publish/appsettings.Production.json
    printf 'Jwt__Key=%040d\nCopyKeys__PrivateKey=\nOlder__Setting=a=b\nPayment__ChainId=80002\nPayment__PayoutContractAddress=0x4444444444444444444444444444444444444444\n' 7 > /etc/decloud/orchestrator.env"
works on bash /root/install.sh --yes --env-file /root/install.env --confirmations 21
says "v1.0.0 is running at"
runs v1.0.0
env_has() { sh_on "grep -qx -- '$1' /etc/decloud/orchestrator.env" || fail "orchestrator.env should have $1"; }
env_has "Jwt__Key=$(printf '%040d' 7)"
env_has "Older__Setting=a=b"
env_has "Payment__PayoutContractAddress=0x4444444444444444444444444444444444444444"
env_has "Payment__RequiredConfirmations=21"
env_has "SocialSignIn__github__ClientId=github-id"
env_has "SocialSignIn__github__ClientSecret=secretpart"
for line in ORCHESTRATOR_DOMAIN=old.example.com ENABLE_WIREGUARD=true REQUIRED_CONFIRMATIONS=21; do
    sh_on "grep -qx '$line' /etc/decloud/install.env" || fail "install.env should have $line"
done
[ "$(on stat -c %a%U /etc/decloud/install.env /etc/decloud/orchestrator.env | sort -u)" = 600root ] || fail "settings must be readable for root alone"
env_value() { sh_on "sed -n 's/^$1=//p' /etc/decloud/orchestrator.env"; }
copy_key="$(env_value CopyKeys__PrivateKey)"
[ -n "$copy_key" ] || fail "no key for the copies of VMs"
fingerprint_key="$(env_value SocialSignIn__FingerprintKey)"
[ -n "$fingerprint_key" ] || fail "no key for the fingerprints of connected accounts"
refused sh_on "grep -r secretpart /var/log/decloud /opt/decloud/publish/"
refused sh_on "ls -d /opt/decloud/.release-* /run/decloud-settings.*"

step "Shows its state, and no secret"
# A machine whose kernel has no WireGuard gets something of the same name to look at.
on ip link show wg-relay-client > /dev/null 2>&1 || on ip link add wg-relay-client type bridge
works on decloud status; says "The Orchestrator runs and is healthy"; says "0 of 0 online"
works on decloud version; says "Orchestrator v1.0.0"
works on decloud nodes; says "No nodes."
works on decloud logs -n 5
works on decloud config; says "(hidden)"; says "http://localhost:1/..."; says "old.example.com"
for secret in secretpart "$copy_key" "$fingerprint_key" mongo:27017 2222222222 0000000007; do
    ! grep -qF -- "$secret" <<< "$out" || fail "config shows a secret"
done

step "Updates to the newest release"
works on decloud update --check; says "Nothing to update"
newest v1.1.0
works on decloud update --check; says "title of v1.1.0"; says "a change"
works on decloud update; runs v1.1.0
works on decloud update; says "Nothing to update"

step "Goes back, and forward again"
works on decloud revert; runs v1.0.0
works on decloud revert v1.1.0; runs v1.1.0

step "A wrong setting: the old ones come back"
sh_on "cp /etc/decloud/orchestrator.env /root/before.env
    sed -i 's/^MONGODB_URI=.*/MONGODB_URI=\"nonsense\"/' /etc/decloud/install.env"
refused on decloud install; says "Going back worked"
runs v1.1.0
sh_on "cmp /root/before.env /etc/decloud/orchestrator.env" || fail "the settings from before should be back"
sh_on "sed -i 's|^MONGODB_URI=.*|MONGODB_URI=\"mongodb://mongo:27017/DeCloud\"|' /etc/decloud/install.env"
works on decloud install --orchestrator-domain new.example.com
sh_on "grep -qx ORCHESTRATOR_DOMAIN=new.example.com /etc/decloud/install.env" || fail "a changed setting should be saved"
works on decloud config; says "new.example.com"

step "A release that rewrites the data can't be reverted"
newest v1.2.0
works on decloud update; runs v1.2.0
refused on decloud revert; says "can't read what v1.2.0 has saved"
runs v1.2.0

step "A broken release goes back by itself"
newest v1.3.0
refused on decloud update; says "Going back worked"
runs v1.2.0

step "A test release comes only by name, and three versions stay"
works on decloud update --check; ! grep -q rc1 <<< "$out" || fail "a test release should not be offered"
works on decloud update --version v1.4.0-rc1; runs v1.4.0-rc1
[ "$(sh_on 'ls -d /opt/decloud/publish.* | wc -l')" = 3 ] || fail "three versions should be on the disk: $(on ls /opt/decloud)"
works on decloud revert; runs v1.2.0
works on decloud restart; runs v1.2.0
[ "$copy_key" = "$(env_value CopyKeys__PrivateKey)" ] || fail "the key for the copies of VMs changed"
[ "$fingerprint_key" = "$(env_value SocialSignIn__FingerprintKey)" ] || fail "the key for the fingerprints of connected accounts changed"

step "Says so when the Orchestrator is down"
on systemctl stop decloud-orchestrator
refused on decloud status; says "is not running"
works on decloud help

echo; echo "All passed."
