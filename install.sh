#!/bin/bash
#
# Installs, updates and reconfigures the DeCloud Orchestrator on an Ubuntu or Debian server.
#
# First install: put install.sh from the newest release and your settings on the server
# (install.env.example shows them), then:
#
#   sudo bash install.sh --env-file install.env
#
# Afterwards 'sudo decloud update' and 'sudo decloud install' run this script.
#
# What it does:
#   1. Downloads a release and checks its signature. Nothing on the server changes before that.
#   2. Hands over to the install.sh inside that release, so a release always installs itself.
#   3. Sets up .NET, WireGuard, Caddy, fail2ban and the firewall, and writes the settings.
#   4. Lets the decloud command start the version. If it isn't healthy in time, the version
#      from before runs again, with its settings.
#
set -e

# Colors
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
CYAN='\033[0;36m'
NC='\033[0m'

log_info() { echo -e "${BLUE}[INFO]${NC} $1"; }
log_success() { echo -e "${GREEN}[✓]${NC} $1"; }
log_warn() { echo -e "${YELLOW}[!]${NC} $1"; }
log_error() { echo -e "${RED}[✗]${NC} $1"; }
log_step() { echo -e "${CYAN}[STEP]${NC} $1"; }

# ============================================================
# Configuration
# ============================================================

INSTALL_DIR="/opt/decloud"
CONFIG_DIR="/etc/decloud"
LOG_DIR="/var/log/decloud"
CADDY_BACKUP_DIR="/etc/decloud/caddy-backups"
ENV_FILE="/etc/decloud/orchestrator.env"      # what the Orchestrator reads
SETTINGS_FILE="/etc/decloud/install.env"      # what this script reads
INSTALL_LOG="$LOG_DIR/install.log"
ENABLE_LOGGING=true
INSTALLER_COPY="/usr/local/share/decloud/install.sh"   # what the decloud command runs

# Releases. The signature must come from the release workflow of this repository, run for
# exactly the version that is asked for.
RELEASES_URL="https://github.com/bekirmfr/DeCloud.Orchestrator/releases"
SIGNED_BY="https://github.com/bekirmfr/DeCloud.Orchestrator/.github/workflows/release.yml@refs/tags"
RELEASE=""            # --release: this version instead of the newest one
RELEASE_DIR=""        # --release-dir: set by the first half of this script for the second
ASSUME_YES=false      # --yes: ask nothing

# cosign checks signatures: of releases here, and of the system VMs' programs in the
# Orchestrator. Same version and checksums as in the Dockerfile.
COSIGN_VERSION="v2.4.1"
COSIGN_SHA256_AMD64="8b24b946dd5809c6bd93de08033bcf6bc0ed7d336b7785787c080f574b89249b"
COSIGN_SHA256_ARM64="3b2e2e3854d0356c45fe6607047526ccd04742d20bd44afb5be91fa2a6e7cb4a"

MONGODB_URI=""

# ============================================================
# Payment/Blockchain Configuration
# ============================================================

# Blockchain network
BLOCKCHAIN_CHAIN_ID=""              # 80002=Polygon Amoy (testnet), 137=Polygon (mainnet)
BLOCKCHAIN_RPC_URL=""               # Alchemy/Infura RPC endpoint
COMPANY_WALLET_ADDRESS=""           # Where customers send USDC to buy credits (default: the orchestrator wallet)
FORMER_COMPANY_WALLETS=""           # From 'decloud secrets replace wallet'
USDC_TOKEN_ADDRESS=""               # USDC token on selected chain

# Orchestrator wallet (SECURITY CRITICAL)
ORCHESTRATOR_WALLET_ADDRESS=""      # Orchestrator's wallet for settlements
ORCHESTRATOR_PRIVATE_KEY=""         # NEVER logged or committed - stored in env file only

# Payment settings
REQUIRED_CONFIRMATIONS=12           # Block confirmations (12 for testnet, 20+ for mainnet)
MIN_SETTLEMENT_AMOUNT=1.0           # Minimum $ to trigger settlement
SETTLEMENT_INTERVAL_HOURS=1         # How often to settle (every hour)

# JWT Secret
JWT_SECRET_KEY=""                   # Will be auto-generated if not provided
OLD_JWT_KEY_FOR_NODES=""            # Only while 'decloud secrets replace login' is under way

# Connecting Google and GitHub accounts (optional, only in install.env)
GOOGLE_CLIENT_ID=""
GOOGLE_CLIENT_SECRET=""
GITHUB_CLIENT_ID=""
GITHUB_CLIENT_SECRET=""

# ============================================================
# Pricing Configuration (Platform Defaults & Floor Rates)
# ============================================================
# Floor rates: the minimum any node operator can charge.
# Default rates: applied to nodes that have not set custom pricing.
# These are platform-level settings — node operators set their own
# rates above the floor via: decloud pricing --cpu 0.012 ...

# CPU
PRICING_FLOOR_CPU=0.002                 # per core per hour (minimum)
PRICING_DEFAULT_CPU=0.004               # per core per hour (platform default)

# Memory
PRICING_FLOOR_MEMORY=0.001              # per GB per hour (minimum)
PRICING_DEFAULT_MEMORY=0.002            # per GB per hour (platform default)

# Storage (disk allocation)
PRICING_FLOOR_STORAGE=0.00002           # per GB per hour (minimum)
PRICING_DEFAULT_STORAGE=0.00005         # per GB per hour (platform default)

# GPU VRAM (both Passthrough and Proxied modes, per GB of VRAM)
PRICING_FLOOR_GPU_VRAM=0.001            # per GB per hour (minimum)
PRICING_DEFAULT_GPU_VRAM=0.003          # per GB per hour (platform default)

# Replication storage (disk allocation for replica sets)
PRICING_FLOOR_REPLICATION=0.0000005     # per MB per hour (minimum)
PRICING_DEFAULT_REPLICATION=0.0000001   # per MB per hour (platform default)

# Bandwidth tiers (platform-set, not operator-overridable)
PRICING_BW_BASIC=0.001                  # Basic (10 Mbps)
PRICING_BW_STANDARD=0.005               # Standard (50 Mbps)
PRICING_BW_PERFORMANCE=0.0201           # Performance (200 Mbps)
PRICING_BW_UNMETERED=0.002              # Unmetered

# Settings below that are empty get their value in complete_settings.
API_PORT=""

# Central Ingress (Caddy): on when INGRESS_DOMAIN is set
INSTALL_CADDY=false
ENABLE_INGRESS="false"
INGRESS_DOMAIN=""
ORCHESTRATOR_DOMAIN=""
ORCHESTRATOR_URL_OVERRIDE=""               # default: https://$ORCHESTRATOR_DOMAIN
CADDY_EMAIL=""
CADDY_DATA_DIR="/var/lib/caddy"
CADDY_LOG_DIR="/var/log/caddy"
DNS_PROVIDER="cloudflare"
CLOUDFLARE_TOKEN=""
CLOUDFLARE_ZONE_ID=""

# WireGuard (peers are added by the Orchestrator)
ENABLE_WIREGUARD=""
WIREGUARD_INTERFACE="wg-relay-client"
WIREGUARD_PORT=51821
TUNNEL_IP=""
TUNNEL_NETWORK="10.20.0.0/16"

SKIP_FAIL2BAN=false

# ============================================================
# Settings: the file, then the flags, then what runs today
# ============================================================

ENV_FILE_GIVEN=""
FROM_FLAGS=()        # names of settings to save in the settings file

setting() { printf -v "$1" '%s' "$2"; FROM_FLAGS+=("$1"); }
value_of() { [ $# -ge 2 ] && [ -n "$2" ] || { log_error "$1 needs a value"; exit 1; }; }

load_settings() {
    # The file comes first, wherever --env-file stands, so that flags win over it.
    local args=("$@") i
    for ((i = 0; i < ${#args[@]}; i++)); do
        [ "${args[i]}" != --env-file ] || ENV_FILE_GIVEN="${args[i+1]:-}"
    done
    if [ -n "$ENV_FILE_GIVEN" ] && [ ! -f "$ENV_FILE_GIVEN" ]; then
        log_error "--env-file: file not found: $ENV_FILE_GIVEN"
        exit 1
    fi
    if [ -n "$ENV_FILE_GIVEN" ] && [ -f "$SETTINGS_FILE" ] && ! cmp -s "$ENV_FILE_GIVEN" "$SETTINGS_FILE"; then
        log_error "This server already has its settings in $SETTINGS_FILE."
        log_error "Change them there and leave --env-file out."
        exit 1
    fi
    local file="${ENV_FILE_GIVEN:-$SETTINGS_FILE}"
    if [ -f "$file" ]; then
        # shellcheck disable=SC1090
        source "$file"
    fi
}

parse_args() {
    while [[ $# -gt 0 ]]; do
        case $1 in
            --release)                  value_of "$@"; RELEASE="$2"; shift 2 ;;
            --release-dir)              value_of "$@"; RELEASE_DIR="$2"; shift 2 ;;
            --yes|-y)                   ASSUME_YES=true; shift ;;
            --no-log)                   ENABLE_LOGGING=false; shift ;;
            --env-file)                 value_of "$@"; shift 2 ;;   # read by load_settings
            --port)                     value_of "$@"; setting API_PORT "$2"; shift 2 ;;
            --mongodb)                  value_of "$@"; setting MONGODB_URI "$2"; shift 2 ;;
            --blockchain-chain-id)      value_of "$@"; setting BLOCKCHAIN_CHAIN_ID "$2"; shift 2 ;;
            --blockchain-rpc)           value_of "$@"; setting BLOCKCHAIN_RPC_URL "$2"; shift 2 ;;
            --company-wallet)           value_of "$@"; setting COMPANY_WALLET_ADDRESS "$2"; shift 2 ;;
            --usdc-token)               value_of "$@"; setting USDC_TOKEN_ADDRESS "$2"; shift 2 ;;
            --orchestrator-wallet)      value_of "$@"; setting ORCHESTRATOR_WALLET_ADDRESS "$2"; shift 2 ;;
            --orchestrator-private-key) value_of "$@"; setting ORCHESTRATOR_PRIVATE_KEY "$2"; shift 2 ;;
            --jwt-secret)               value_of "$@"; setting JWT_SECRET_KEY "$2"; shift 2 ;;
            --confirmations)            value_of "$@"; setting REQUIRED_CONFIRMATIONS "$2"; shift 2 ;;
            --min-settlement)           value_of "$@"; setting MIN_SETTLEMENT_AMOUNT "$2"; shift 2 ;;
            --ingress-domain)           value_of "$@"; setting INGRESS_DOMAIN "$2"; shift 2 ;;
            --orchestrator-domain)      value_of "$@"; setting ORCHESTRATOR_DOMAIN "$2"; shift 2 ;;
            --orchestrator-url)         value_of "$@"; setting ORCHESTRATOR_URL_OVERRIDE "$2"; shift 2 ;;
            --caddy-email)              value_of "$@"; setting CADDY_EMAIL "$2"; shift 2 ;;
            --cloudflare-token)         value_of "$@"; setting CLOUDFLARE_TOKEN "$2"; shift 2 ;;
            --cloudflare-zone-id)       value_of "$@"; setting CLOUDFLARE_ZONE_ID "$2"; shift 2 ;;
            --enable-wireguard)         setting ENABLE_WIREGUARD true; shift ;;
            --tunnel-ip)                value_of "$@"; setting TUNNEL_IP "$2"; shift 2 ;;
            --skip-fail2ban)            setting SKIP_FAIL2BAN true; shift ;;
            --force)                    shift ;;   # nothing is built here any more
            --escrow-contract|--platform-fee)
                log_warn "$1 is ignored: it is a setting in appsettings.json"
                shift 2
                ;;
            --help|-h)                  show_help; exit 0 ;;
            *)
                log_error "Unknown option: $1"
                log_error "All options: bash $0 --help"
                exit 1
                ;;
        esac
    done
}

# Settings that used to be given as flags on every update are not in the settings file of an
# older server. The running version knows them; from now on the file does.
complete_settings() {
    local running="$INSTALL_DIR/publish/appsettings.Production.json"
    if [ -f "$running" ]; then
        from_running INGRESS_DOMAIN '.CentralIngress | select(.Enabled) | .BaseDomain'
        from_running ORCHESTRATOR_DOMAIN '.CentralIngress.OrchestratorDomain'
        from_running CADDY_EMAIL '.CentralIngress.AcmeEmail'
        from_running ENABLE_WIREGUARD '.WireGuard.Enabled | select(.) | tostring'
        from_running API_PORT '.Urls | capture(":(?<p>[0-9]+)$").p | select(. != "5050")'
    fi
    if [ -z "$TUNNEL_IP" ] && [ -f "/etc/wireguard/${WIREGUARD_INTERFACE}.conf" ]; then
        TUNNEL_IP=$(sed -n 's|^Address = \([0-9.]*\)/24$|\1|p' "/etc/wireguard/${WIREGUARD_INTERFACE}.conf")
    fi

    API_PORT="${API_PORT:-5050}"
    ORCHESTRATOR_DOMAIN="${ORCHESTRATOR_DOMAIN:-decloud.stackfi.tech}"
    ENABLE_WIREGUARD="${ENABLE_WIREGUARD:-false}"
    TUNNEL_IP="${TUNNEL_IP:-10.20.0.1}"
    if [ -n "$INGRESS_DOMAIN" ]; then
        INSTALL_CADDY=true
        ENABLE_INGRESS="true"
    else
        INSTALL_CADDY=false
        ENABLE_INGRESS="false"
    fi
    ORCHESTRATOR_URL_EFFECTIVE="${ORCHESTRATOR_URL_OVERRIDE:-https://${ORCHESTRATOR_DOMAIN}}"
}

from_running() {
    [ -z "${!1}" ] || return 0
    local value
    value=$(jq -r "$2 // empty" "$INSTALL_DIR/publish/appsettings.Production.json" 2>/dev/null) || true
    [ -n "$value" ] || return 0
    setting "$1" "$value"
    log_info "$1 is not in the settings file yet, taken from the running version: $value"
}

# Only after the new version has proved healthy, so a wrong setting is not kept.
save_settings() {
    local name new
    if [ ! -f "$SETTINGS_FILE" ]; then
        install -m 600 "${ENV_FILE_GIVEN:-/dev/null}" "$SETTINGS_FILE"
    fi
    [ ${#FROM_FLAGS[@]} -gt 0 ] || return 0
    new=$(mktemp "$SETTINGS_FILE.XXXXXX")   # mktemp makes it readable for root alone
    cat "$SETTINGS_FILE" > "$new"
    for name in "${FROM_FLAGS[@]}"; do
        sed -i -E "/^(export )?$name=/d" "$new"
        printf '%s=%q\n' "$name" "${!name}" >> "$new"
    done
    mv "$new" "$SETTINGS_FILE"
    log_success "Saved in $SETTINGS_FILE: $(printf '%s\n' "${FROM_FLAGS[@]}" | sort -u | paste -sd' ')"
}

ask() {   # yes when --yes was given
    [ "$ASSUME_YES" = false ] || return 0
    local reply
    read -r -p "$1 (y/N): " reply || true
    [[ "$reply" =~ ^[Yy]$ ]]
}

init_logging() {
    if [ "$ENABLE_LOGGING" = false ]; then
        return 0
    fi
    
    # Create log directory
    mkdir -p "$LOG_DIR"
    touch "$INSTALL_LOG"
    chmod 644 "$INSTALL_LOG"
    
    # Redirect all output to both terminal and log file
    exec 1> >(tee -a "$INSTALL_LOG" 9>&-)   # not holding the lock
    exec 2>&1
    
    echo "==================================================================="
    echo "DeCloud Orchestrator installation"
    echo "Started: $(date '+%Y-%m-%d %H:%M:%S')"
    echo "Log: $INSTALL_LOG"
    echo "==================================================================="
    echo ""
}

show_help() {
    cat << 'EOF'
Installs, updates and reconfigures the DeCloud Orchestrator.

First install:
  sudo bash install.sh --env-file install.env

Afterwards:
  sudo decloud update       the newest release
  sudo decloud install      changed settings
  decloud help

The settings live in /etc/decloud/install.env. install.env.example in the repository
explains each one. A setting given as a flag is saved there too. Don't give secrets as
flags: they stay in the shell's history.

Options:
  --env-file <file>                  Your settings, for the first install
  --release <version>                Install this release instead of the newest one
  --yes, -y                          Ask nothing
  --no-log                           Write no log in /var/log/decloud/install.log

Required settings:
  --mongodb <uri>                    MONGODB_URI, secret
  --orchestrator-wallet <address>    ORCHESTRATOR_WALLET_ADDRESS
  --orchestrator-private-key <key>   ORCHESTRATOR_PRIVATE_KEY, secret

Payments:
  --blockchain-chain-id <id>         80002 = Polygon Amoy (test money), 137 = Polygon
  --blockchain-rpc <url>             Address of a blockchain server (Alchemy, Infura, ...)
  --company-wallet <address>         Wallet customers pay to. Default: the orchestrator
                                     wallet. Required on Polygon.
  --usdc-token <address>             The USDC contract on that chain
  --confirmations <n>                Blocks to wait for a payment (default 12, 20 or more on Polygon)
  --min-settlement <amount>          Smallest payout run in USDC (default 1.0)

Website:
  --orchestrator-domain <domain>     Domain of the website
  --orchestrator-url <url>           Its full address, if it isn't https://<domain>
  --ingress-domain <domain>          VMs get addresses under this domain. Sets up Caddy.
  --caddy-email <email>              For the certificates
  --cloudflare-token <token>         CLOUDFLARE_TOKEN, secret
  --cloudflare-zone-id <id>          Cloudflare zone of the domain
  --port <port>                      Port of the Orchestrator itself (default 5050)

Other:
  --enable-wireguard                 The tunnel to nodes behind a home router
  --tunnel-ip <ip>                   Address of this server in it (default 10.20.0.1)
  --jwt-secret <key>                 JWT_SECRET_KEY, secret. Made for you if left out.
  --skip-fail2ban                    Don't install fail2ban

Examples:
  First install with your settings:
    sudo bash install.sh --env-file install.env

  A particular release:
    sudo bash install.sh --env-file install.env --release v1.2.0
EOF
}

# ============================================================
# First half: download a release and hand over to it
# ============================================================

check_machine() {
    if [ "$EUID" -ne 0 ]; then
        log_error "This script must be run as root (use sudo)"
        exit 1
    fi
    . /etc/os-release 2>/dev/null || true
    if [[ "$ID" != "ubuntu" && "$ID" != "debian" ]]; then
        log_error "Only Ubuntu and Debian are supported, this is: ${PRETTY_NAME:-unknown}"
        exit 1
    fi
    # Both use /opt/decloud/publish and the decloud command.
    if [ -e /etc/systemd/system/decloud-node-agent.service ]; then
        log_error "This machine is a DeCloud node. The Orchestrator needs a machine of its own."
        exit 1
    fi
}

take_lock() {
    [ -z "${DECLOUD_LOCKED:-}" ] || return 0
    exec 9>/run/lock/decloud.lock
    if ! flock -n 9; then
        log_error "Another decloud command is changing the server. Try again when it is done."
        exit 1
    fi
    export DECLOUD_LOCKED=1
}

# Runs a command and shows what it said only when it fails.
quiet() {
    local out
    if ! out=$("$@" 2>&1); then
        echo "$out" | tail -30
        log_error "This failed: $*"
        return 1
    fi
}

install_dependencies() {
    local package missing=()
    for package in ca-certificates curl gnupg iproute2 jq openssl ufw; do
        dpkg -s "$package" > /dev/null 2>&1 || missing+=("$package")
    done
    [ ${#missing[@]} -gt 0 ] || return 0
    log_step "Installing ${missing[*]} ..."
    export DEBIAN_FRONTEND=noninteractive
    quiet apt-get update -qq
    quiet apt-get install -y -qq "${missing[@]}"
}

install_cosign() {
    local dest="/usr/local/bin/cosign" arch sha
    case "$(uname -m)" in
        x86_64|amd64)  arch="amd64" sha="$COSIGN_SHA256_AMD64" ;;
        aarch64|arm64) arch="arm64" sha="$COSIGN_SHA256_ARM64" ;;
        *) log_error "Unsupported processor: $(uname -m)"; exit 1 ;;
    esac
    ! echo "$sha  $dest" | sha256sum -c --status 2>/dev/null || return 0

    log_step "Installing cosign ${COSIGN_VERSION} (checks signatures) ..."
    curl -fsSL --retry 3 --retry-delay 2 -o "$dest.tmp" \
        "https://github.com/sigstore/cosign/releases/download/${COSIGN_VERSION}/cosign-linux-${arch}"
    if ! echo "$sha  $dest.tmp" | sha256sum -c --status; then
        rm -f "$dest.tmp"
        log_error "The downloaded cosign has the wrong checksum"
        exit 1
    fi
    chmod 755 "$dest.tmp"
    mv "$dest.tmp" "$dest"
}

# Sets RELEASE_DIR to the unpacked release. Everything is checked before it is unpacked.
get_release() {
    if [ -z "$RELEASE" ]; then
        RELEASE=$(curl -fsSLI --retry 3 -o /dev/null -w '%{url_effective}' "$RELEASES_URL/latest") || true
        RELEASE="${RELEASE##*/}"
        if [[ "$RELEASE" != v* ]]; then
            log_error "Found no release at $RELEASES_URL"
            exit 1
        fi
    fi
    if ! [[ "$RELEASE" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
        log_error "Not a release: $RELEASE (a release looks like v1.2.0)"
        exit 1
    fi

    mkdir -p "$INSTALL_DIR"
    rm -rf "$INSTALL_DIR"/.release-*   # left by an attempt that was cut off
    if [ -s "$INSTALL_DIR/publish.$RELEASE/server/install.sh" ]; then
        RELEASE_DIR="$INSTALL_DIR/publish.$RELEASE"   # checked when it was unpacked
        log_success "$RELEASE is on the disk already"
        return 0
    fi

    log_step "Downloading $RELEASE ..."
    local dir tarball="decloud-orchestrator-$RELEASE.tar.gz" file
    dir=$(mktemp -d "$INSTALL_DIR/.release-XXXXXX")
    trap 'rm -rf "$INSTALL_DIR"/.release-*' EXIT
    for file in manifest.json manifest.json.sig manifest.json.pem "$tarball"; do
        if ! curl -fsSL --retry 3 --retry-delay 2 -o "$dir/$file" "$RELEASES_URL/download/$RELEASE/$file"; then
            log_error "Can't download $file of $RELEASE. Does that release exist? See $RELEASES_URL"
            exit 1
        fi
    done

    if ! quiet /usr/local/bin/cosign verify-blob \
        --signature "$dir/manifest.json.sig" --certificate "$dir/manifest.json.pem" \
        --certificate-identity "$SIGNED_BY/$RELEASE" \
        --certificate-oidc-issuer https://token.actions.githubusercontent.com \
        "$dir/manifest.json"; then
        log_error "The signature of $RELEASE is not right. Nothing was changed."
        exit 1
    fi
    if [ "$(jq -r .version "$dir/manifest.json")" != "$RELEASE" ] \
        || ! echo "$(jq -r --arg f "$tarball" '.sha256[$f]' "$dir/manifest.json")  $dir/$tarball" | sha256sum -c --status; then
        log_error "The download is not what was signed as $RELEASE. Nothing was changed."
        exit 1
    fi
    tar -xzf "$dir/$tarball" -C "$dir" --no-same-owner
    RELEASE_DIR="$dir/app"
    log_success "$RELEASE is downloaded and its signature is right"
}

# ============================================================
# Checks of the settings
# ============================================================

validate_wallet_address() {
    local wallet="$1"
    local name="$2"
    
    if [ -z "$wallet" ]; then
        log_error "$name is required"
        return 1
    fi
    
    # Check for null address
    if [ "$wallet" == "0x0000000000000000000000000000000000000000" ]; then
        log_error "$name cannot be null address (0x000...000)"
        return 1
    fi
    
    # Check format (0x followed by 40 hex characters)
    if ! [[ "$wallet" =~ ^0x[a-fA-F0-9]{40}$ ]]; then
        log_warn "$name format may be invalid (expected: 0x + 40 hex chars)"
        if ! ask "Continue anyway?"; then
            return 1
        fi
    fi
    
    return 0
}

validate_private_key() {
    local key="$1"
    
    if [ -z "$key" ]; then
        log_error "Orchestrator private key is required"
        log_error "Set ORCHESTRATOR_PRIVATE_KEY in the settings file"
        return 1
    fi
    
    # Check for placeholder
    if [ "$key" == "_NEVER_COMMIT_THIS_USE_ENV_VAR_" ]; then
        log_error "Cannot use placeholder private key value"
        log_error "Set ORCHESTRATOR_PRIVATE_KEY in the settings file"
        return 1
    fi
    
    # Check format (0x followed by 64 hex characters)
    if ! [[ "$key" =~ ^0x[a-fA-F0-9]{64}$ ]]; then
        log_warn "Private key format may be invalid (expected: 0x + 64 hex chars)"
        if ! ask "Continue anyway?"; then
            return 1
        fi
    fi
    
    return 0
}

check_blockchain_config() {
    log_step "Validating blockchain configuration..."
    
    # Validate wallet address
    if ! validate_wallet_address "$ORCHESTRATOR_WALLET_ADDRESS" "Orchestrator wallet address"; then
        exit 1
    fi
    log_success "Wallet address validated"
    
    # Validate private key
    if ! validate_private_key "$ORCHESTRATOR_PRIVATE_KEY"; then
        exit 1
    fi
    log_success "Private key validated"
    
    # Check blockchain parameters if provided
    if [ -n "$BLOCKCHAIN_CHAIN_ID" ]; then
        log_info "Blockchain network: Chain ID $BLOCKCHAIN_CHAIN_ID"
        
        if [ "$BLOCKCHAIN_CHAIN_ID" == "137" ]; then
            log_warn "Detected Polygon MAINNET - ensure this is intentional"
            if [ "$REQUIRED_CONFIRMATIONS" -lt 20 ]; then
                log_warn "Mainnet should use 20+ confirmations (currently: $REQUIRED_CONFIRMATIONS)"
            fi
        elif [ "$BLOCKCHAIN_CHAIN_ID" == "80002" ]; then
            log_info "Detected Polygon Amoy TESTNET"
        else
            log_warn "Unknown chain ID: $BLOCKCHAIN_CHAIN_ID"
        fi
    fi
    
    # Customers' payments go to the orchestrator wallet unless another one is named.
    # Not with real money: this server holds the orchestrator wallet's key.
    if [ -z "$COMPANY_WALLET_ADDRESS" ]; then
        if [ "$BLOCKCHAIN_CHAIN_ID" == "137" ]; then
            log_error "On mainnet COMPANY_WALLET_ADDRESS is required: the wallet customers pay to must not be one whose key is on this server"
            exit 1
        fi
        COMPANY_WALLET_ADDRESS="$ORCHESTRATOR_WALLET_ADDRESS"
    fi
    if ! validate_wallet_address "$COMPANY_WALLET_ADDRESS" "Company wallet address"; then
        exit 1
    fi
    log_success "Company wallet address validated"
    
    if [ -n "$USDC_TOKEN_ADDRESS" ]; then
        if ! validate_wallet_address "$USDC_TOKEN_ADDRESS" "USDC token address"; then
            exit 1
        fi
        log_success "USDC token address validated"
    fi
    
    # Validate RPC URL if provided
    if [ -n "$BLOCKCHAIN_RPC_URL" ]; then
        if [[ ! "$BLOCKCHAIN_RPC_URL" =~ ^https?:// ]]; then
            log_error "Blockchain RPC URL must start with http:// or https://"
            exit 1
        fi
        log_success "RPC URL validated"
    fi
}

choose_jwt_secret() {
    # A new key signs everyone out and makes every node register again, so the key stays
    # unless the settings name another one.
    if [ -z "$JWT_SECRET_KEY" ]; then
        JWT_SECRET_KEY=$(sed -n 's/^Jwt__Key=//p' "$ENV_FILE" 2>/dev/null | tail -1) || true
    fi
    if [ -z "$JWT_SECRET_KEY" ]; then
        JWT_SECRET_KEY=$(openssl rand -base64 32)
        log_success "Made a key for logins"
    fi
    if [ ${#JWT_SECRET_KEY} -lt 32 ]; then
        log_error "JWT_SECRET_KEY is too short (at least 32 characters)"
        exit 1
    fi
}

check_resources() {
    log_step "Checking system resources..."
    
    local cpu_cores=$(nproc)
    local total_mem=$(free -m | awk '/^Mem:/{print $2}')
    local disk_free=$(df -BG / | awk 'NR==2 {print $4}' | sed 's/G//')
    
    local issues=0
    
    if [ $cpu_cores -lt 2 ]; then
        log_warn "CPU cores: $cpu_cores (recommended: 2+)"
        issues=$((issues + 1))
    else
        log_success "CPU cores: $cpu_cores"
    fi
    
    if [ $total_mem -lt 2048 ]; then
        log_warn "RAM: ${total_mem}MB (recommended: 2GB+)"
        issues=$((issues + 1))
    else
        log_success "RAM: ${total_mem}MB"
    fi
    
    if [ $disk_free -lt 10 ]; then
        log_warn "Disk space: ${disk_free}GB (recommended: 10GB+)"
        issues=$((issues + 1))
    else
        log_success "Disk space: ${disk_free}GB free"
    fi
    
    if [ $issues -gt 0 ]; then
        ask "$issues resource warnings. Continue?" || exit 1
    fi
}

check_mongodb() {
    log_step "Checking MongoDB connection..."
    
    if [ -z "$MONGODB_URI" ]; then
        log_error "MongoDB URI is required"
        log_info "Set MONGODB_URI in the settings file"
        exit 1
    fi
    
    log_success "MongoDB URI provided"
}

check_cloudflare_token() {
    if [ "$INSTALL_CADDY" = true ] && [ -z "$CLOUDFLARE_TOKEN" ]; then
        log_warn "No Cloudflare token provided"
        log_warn "Wildcard SSL certificates will not be provisioned"
        ask "Continue without SSL?" || exit 1
    fi
}

check_wireguard_params() {
    if [ "$ENABLE_WIREGUARD" = true ]; then
        log_step "Validating WireGuard parameters..."
        
        # Validate tunnel IP format
        if [[ ! "$TUNNEL_IP" =~ ^10\.20\.[0-9]+\.[0-9]+$ ]]; then
            log_error "Invalid tunnel IP: $TUNNEL_IP"
            log_info "Must be in 10.20.0.0/16 range"
            exit 1
        fi
        
        log_success "WireGuard parameters validated"
        log_info "Tunnel IP: $TUNNEL_IP"
        log_info "Tunnel network: $TUNNEL_NETWORK"
        log_info "NOTE: Relay peers will be added dynamically during registration"
    fi
}

# ============================================================
# Programs the server needs
# ============================================================

install_dotnet() {
    if dotnet --list-runtimes 2>/dev/null | grep -q "^Microsoft.AspNetCore.App 8\."; then
        log_success ".NET 8 is installed"
        return 0
    fi
    log_step "Installing .NET 8 ..."
    export DEBIAN_FRONTEND=noninteractive
    quiet apt-get update -qq
    if ! apt-get install -y -qq aspnetcore-runtime-8.0 > /dev/null 2>&1; then
        # Not in this system's own packages: take it from Microsoft's.
        local deb
        deb=$(mktemp)
        ( . /etc/os-release && quiet curl -fsSL -o "$deb" \
            "https://packages.microsoft.com/config/$ID/$VERSION_ID/packages-microsoft-prod.deb" )
        quiet dpkg -i "$deb"
        rm -f "$deb"
        quiet apt-get update -qq
        quiet apt-get install -y -qq aspnetcore-runtime-8.0
    fi
    log_success ".NET 8 installed"
}

install_nodejs() {
    if command -v node &> /dev/null; then
        local node_version=$(node --version | cut -d'v' -f2 | cut -d'.' -f1)
        if [ "$node_version" -ge 20 ]; then
            log_success "Node.js already installed ($(node --version))"
            return
        fi
    fi
    
    log_step "Installing Node.js 20 LTS..."
    
    curl -fsSL https://deb.nodesource.com/setup_20.x | bash - > /dev/null 2>&1
    quiet apt-get install -y -qq nodejs
    
    log_success "Node.js installed ($(node --version))"
}

install_wireguard() {
    if [ "$ENABLE_WIREGUARD" = false ]; then
        log_info "WireGuard not enabled (ENABLE_WIREGUARD in the settings file)"
        log_warn "CGNAT nodes will NOT be reachable without WireGuard"
        return 0
    fi
    
    log_step "Installing WireGuard..."
    
    # Check if already installed
    if command -v wg &> /dev/null; then
        local wg_version=$(wg --version 2>&1 | head -n1)
        log_success "WireGuard already installed: $wg_version"
        return 0
    fi
    
    # Determine OS version for optimization
    local os_version=$(. /etc/os-release && echo "$VERSION_ID")
    local os_version_major=$(echo "$os_version" | cut -d'.' -f1)
    
    log_info "Detected version $os_version"
    
    # Update package cache (CRITICAL - prevents 404 errors)
    log_info "Updating package cache..."
    if apt-get update -qq 2>&1 | tee -a "$INSTALL_LOG" | grep -qi "err:"; then
        log_warn "Package cache update had warnings (check $INSTALL_LOG)"
    else
        log_info "Package cache updated successfully"
    fi
    
    # Ubuntu 24.04+ has WireGuard built into kernel - only need userspace tools
    if [ "$os_version_major" -ge 24 ]; then
        log_info "Ubuntu 24.04+ detected - installing userspace tools only"
        
        if ! apt-get install -y wireguard-tools 2>&1 | tee -a "$INSTALL_LOG" > /dev/null; then
            log_error "Failed to install WireGuard tools"
            log_error "Check installation log at: $INSTALL_LOG"
            log_error "Try manually: sudo apt-get install -y wireguard-tools"
            return 1
        fi
    else
        # Ubuntu < 24.04 needs kernel headers and DKMS
        log_info "Ubuntu $os_version - installing full WireGuard package with DKMS"
        
        # Install kernel headers first (needed for DKMS)
        local kernel_version=$(uname -r)
        log_info "Installing kernel headers for $kernel_version..."
        
        if apt-get install -y linux-headers-${kernel_version} 2>&1 | tee -a "$INSTALL_LOG" > /dev/null; then
            log_info "Kernel headers installed"
        else
            log_warn "Kernel headers installation had issues (might still work with in-tree module)"
        fi
        
        # Install WireGuard
        if ! apt-get install -y wireguard wireguard-tools 2>&1 | tee -a "$INSTALL_LOG" > /dev/null; then
            log_error "Failed to install WireGuard"
            log_error "Check installation log at: $INSTALL_LOG"
            log_error "Try manually: sudo apt-get install -y wireguard wireguard-tools"
            return 1
        fi
    fi
    
    # Verify installation
    if ! command -v wg &> /dev/null; then
        log_error "WireGuard command not found after installation"
        log_error "Installation may have failed silently"
        return 1
    fi
    
    # Check kernel module (informational only)
    if modinfo wireguard &> /dev/null 2>&1; then
        log_info "WireGuard kernel module available"
    elif [ "$os_version_major" -ge 24 ]; then
        log_info "WireGuard module built into kernel (Ubuntu 24.04+)"
    else
        log_warn "WireGuard kernel module not detected (might still work)"
    fi
    
    local wg_version=$(wg --version 2>&1 | head -n1)
    log_success "WireGuard installed: $wg_version"
    
    return 0
}

configure_wireguard_interface() {
    if [ "$ENABLE_WIREGUARD" = false ]; then
        return
    fi
    
    log_step "Configuring WireGuard tunnel interface..."
    
    # Create WireGuard directory
    mkdir -p /etc/wireguard
    chmod 700 /etc/wireguard
    
    # Generate orchestrator keypair
    if [ ! -f /etc/wireguard/orchestrator-private.key ]; then
        log_info "Generating WireGuard keypair for orchestrator..."
        wg genkey | tee /etc/wireguard/orchestrator-private.key | wg pubkey > /etc/wireguard/orchestrator-public.key
        chmod 600 /etc/wireguard/orchestrator-private.key
        chmod 644 /etc/wireguard/orchestrator-public.key
        
        local pubkey=$(cat /etc/wireguard/orchestrator-public.key)
        log_success "Orchestrator public key generated: $pubkey"
        log_info "This key will be provided to relay nodes during provisioning"
    else
        log_info "Using existing orchestrator keypair"
    fi
    
    local private_key=$(cat /etc/wireguard/orchestrator-private.key)
    
    # Create WireGuard configuration (NO PEERS - added dynamically)
    cat > /etc/wireguard/${WIREGUARD_INTERFACE}.conf << EOF
# DeCloud Orchestrator WireGuard Tunnel
# Peers are managed dynamically by OrchestratorWireGuardManager service
# DO NOT manually add peers - they are added automatically during relay registration

[Interface]
Address = ${TUNNEL_IP}/24
PrivateKey = ${private_key}
ListenPort = ${WIREGUARD_PORT}

# Routing for tunnel network
PostUp = ip route add ${TUNNEL_NETWORK} dev ${WIREGUARD_INTERFACE} 2>/dev/null || true
PreDown = ip route del ${TUNNEL_NETWORK} dev ${WIREGUARD_INTERFACE} 2>/dev/null || true

# NOTE: [Peer] sections added dynamically when relay nodes register
# Managed by: OrchestratorWireGuardManager
# To view current peers: wg show ${WIREGUARD_INTERFACE}
EOF
    
    chmod 600 /etc/wireguard/${WIREGUARD_INTERFACE}.conf
    
    log_success "WireGuard configuration created"
    log_info "Interface: ${WIREGUARD_INTERFACE}"
    log_info "Tunnel IP: ${TUNNEL_IP}"
    log_info "Peers: None (added dynamically during relay registration)"
    
    # Enable and start WireGuard
    log_info "Starting WireGuard interface..."
    systemctl enable wg-quick@${WIREGUARD_INTERFACE} --quiet 2>/dev/null || true
    systemctl start wg-quick@${WIREGUARD_INTERFACE} 2>/dev/null || true
    
    # Verify interface is up
    sleep 2
    if systemctl is-active --quiet wg-quick@${WIREGUARD_INTERFACE}; then
        log_success "WireGuard interface active"
        
        # Show interface details
        local addr=$(ip addr show ${WIREGUARD_INTERFACE} 2>/dev/null | grep "inet " | awk '{print $2}')
        if [ -n "$addr" ]; then
            log_info "Interface address: $addr"
        fi
    else
        log_warn "WireGuard interface not active (this is OK, will activate when first peer is added)"
    fi
}

install_caddy() {
    if [ "$INSTALL_CADDY" = false ]; then
        return
    fi
    
    log_step "Installing Caddy..."
    
    if command -v caddy &> /dev/null; then
        log_success "Caddy already installed"
        return
    fi
    
    # Install Caddy with Cloudflare DNS plugin
    quiet apt-get install -y -qq debian-keyring debian-archive-keyring apt-transport-https
    curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/gpg.key' | gpg --dearmor -o /usr/share/keyrings/caddy-stable-archive-keyring.gpg > /dev/null 2>&1
    curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/debian.deb.txt' | tee /etc/apt/sources.list.d/caddy-stable.list > /dev/null 2>&1
    
    quiet apt-get update -qq
    quiet apt-get install -y -qq caddy
    
    log_success "Caddy installed"
}

configure_caddy() {
    if [ "$INSTALL_CADDY" = false ]; then
        return
    fi
    
    log_step "Configuring Caddy for central ingress..."
    
    mkdir -p "$CADDY_DATA_DIR" "$CADDY_LOG_DIR" /etc/caddy "$CADDY_BACKUP_DIR"
    chown caddy:caddy "$CADDY_DATA_DIR" "$CADDY_LOG_DIR" 2>/dev/null || true
    
    # Configure Cloudflare token in systemd
    if [ -n "$CLOUDFLARE_TOKEN" ]; then
        log_info "Configuring Cloudflare API token for Caddy..."
        mkdir -p /etc/systemd/system/caddy.service.d
        
        cat > /etc/systemd/system/caddy.service.d/cloudflare.conf << EOF
[Service]
Environment="CF_API_TOKEN=${CLOUDFLARE_TOKEN}"
AmbientCapabilities=CAP_NET_BIND_SERVICE
LimitNOFILE=1048576
Restart=always
RestartSec=5
EOF
        
        chmod 600 /etc/systemd/system/caddy.service.d/cloudflare.conf
        systemctl daemon-reload
        log_success "Cloudflare token configured in systemd"
    fi
    
    # Create Caddyfile
    cat > /etc/caddy/Caddyfile << EOF
# DeCloud Central Ingress Gateway

{
    # Enable admin API (localhost only)
    admin localhost:2019
    
    # Logging
    log {
        output file $CADDY_LOG_DIR/caddy.log {
            roll_size 100mb
            roll_keep 10
            roll_keep_for 720h
        }
        format json
        level INFO
    }
    
    # Global TLS settings
    email $CADDY_EMAIL
    
    # Security headers
    servers {
        protocols h1 h2 h3
        strict_sni_host on
    }
}

# Health check endpoint (HTTP only)
:8081 {
    respond /health "OK" 200
    respond /ready "OK" 200
    
    log {
        output discard
    }
}

# Note: VM ingress routes (*.${INGRESS_DOMAIN}) are managed dynamically
# via the Caddy Admin API by the Orchestrator's CentralIngressService
EOF
    
    chown caddy:caddy /etc/caddy/Caddyfile
    chmod 644 /etc/caddy/Caddyfile

    # ── Bootstrap base Caddy config via admin API ─────────────────
    # Caddy must have the central_ingress server with :80/:443 listeners
    # from the start. Without this, the orchestrator's CentralCaddyManager
    # has no server to push routes into on first startup.
    # This is idempotent — safe to run on reinstall.
    bootstrap_caddy_base_config
    # ───────────────────────────────────────────────────────────────────
    
    log_success "Caddy configured"
}

bootstrap_caddy_base_config() {
    if [ "$INSTALL_CADDY" = false ]; then
        return
    fi

    log_step "Bootstrapping Caddy base ingress config..."

    # Start Caddy temporarily if not running so admin API is available
    local caddy_was_stopped=false
    if ! systemctl is-active --quiet caddy; then
        systemctl start caddy
        sleep 3
        caddy_was_stopped=true
    fi

    # Wait for admin API to be ready (max 15s)
    local retries=0
    until curl -sf http://localhost:2019/config/ > /dev/null 2>&1; do
        retries=$((retries + 1))
        if [ $retries -ge 15 ]; then
            log_warn "Caddy admin API not ready after 15s — skipping base config bootstrap"
            return
        fi
        sleep 1
    done

    # Already set up (a reinstall or update): leave it alone. The running
    # Orchestrator owns this config from its first start (its own route, every
    # VM route, TLS) and pushes all of it again when it restarts. Loading the
    # empty base here would cut off the site and every node heartbeat for the
    # whole build, while the old Orchestrator keeps judging nodes as silent.
    if curl -sf "http://localhost:2019/config/apps/http/servers/central_ingress/listen" \
        | grep -q "443"; then
        log_success "Caddy central_ingress already configured — left as is (the Orchestrator refreshes it on start)"
        return
    fi

    # Build TLS config based on whether we have Cloudflare credentials
    local tls_config='{}'
    if [ -n "$CLOUDFLARE_TOKEN" ] && [ -n "$CLOUDFLARE_ZONE_ID" ]; then
        tls_config=$(cat << TLSJSON
{
  "automation": {
    "policies": [
      {
        "subjects": ["*.${INGRESS_DOMAIN}"],
        "issuers": [
          {
            "module": "acme",
            "email": "${CADDY_EMAIL}",
            "challenges": {
              "dns": {
                "provider": {
                  "name": "cloudflare",
                  "api_token": "${CLOUDFLARE_TOKEN}"
                }
              }
            }
          }
        ]
      },
      {
        "issuers": [
          {
            "module": "acme",
            "email": "${CADDY_EMAIL}"
          }
        ],
        "on_demand": true
      }
    ],
    "on_demand": {
      "permission": {
        "module": "http",
        "endpoint": "http://localhost:5050/api/central-ingress/domain-check"
      }
    }
  }
}
TLSJSON
)
    fi

    # Push base config — central_ingress server listening on :80/:443
    local response
    response=$(curl -sf -X POST http://localhost:2019/load \
        -H "Content-Type: application/json" \
        -d "{
            \"admin\": {\"listen\": \"localhost:2019\"},
            \"logging\": {
                \"logs\": {
                    \"default\": {
                        \"writer\": {\"output\": \"file\", \"filename\": \"${CADDY_LOG_DIR}/caddy.log\"},
                        \"encoder\": {\"format\": \"json\"},
                        \"level\": \"INFO\"
                    }
                }
            },
            \"apps\": {
                \"http\": {
                    \"servers\": {
                        \"central_ingress\": {
                            \"listen\": [\":80\", \":443\"],
                            \"routes\": [],
                            \"protocols\": [\"h1\"],
                            \"automatic_https\": {
                                \"disable\": false,
                                \"disable_redirects\": false
                            }
                        },
                        \"health\": {
                            \"listen\": [\":8081\"],
                            \"routes\": [
                                {\"match\": [{\"path\": [\"/health\"]}], \"handle\": [{\"handler\": \"static_response\", \"body\": \"OK\", \"status_code\": 200}]},
                                {\"match\": [{\"path\": [\"/ready\"]}], \"handle\": [{\"handler\": \"static_response\", \"body\": \"OK\", \"status_code\": 200}]}
                            ]
                        }
                    }
                },
                \"tls\": ${tls_config}
            }
        }" 2>&1) || true

    if curl -sf "http://localhost:2019/config/apps/http/servers/central_ingress/listen" \
        | grep -q "443" 2>/dev/null; then
        log_success "Caddy central_ingress server bootstrapped on :80/:443"

        # Save as golden master so init-decloud-caddy.sh finds it on restart
        mkdir -p "$CADDY_BACKUP_DIR"
        curl -sf http://localhost:2019/config/ > "${CADDY_BACKUP_DIR}/golden-master.json" 2>/dev/null || true
        log_success "Golden master config saved: ${CADDY_BACKUP_DIR}/golden-master.json"
    else
        log_warn "Could not verify Caddy is listening on :443 — orchestrator will initialize on first start"
        log_info "Response: $response"
    fi
}

install_fail2ban() {
    if [ "$SKIP_FAIL2BAN" = true ]; then
        return
    fi
    
    log_step "Installing fail2ban..."
    
    if command -v fail2ban-client &> /dev/null; then
        log_success "fail2ban already installed"
        return
    fi
    
    # The package's own SSH jail is all we need. No jail for the API: it logs to
    # the journal and sees every client as Caddy's localhost address, and a jail
    # whose log file is missing stops fail2ban from starting at all.
    quiet apt-get install -y -qq fail2ban
    systemctl enable --now fail2ban --quiet 2>/dev/null || true

    log_success "fail2ban installed (SSH protection)"
}

create_directories() {
    log_step "Creating directories..."
    
    mkdir -p "$INSTALL_DIR"
    mkdir -p "$CONFIG_DIR"
    mkdir -p "$LOG_DIR"
    mkdir -p "$CADDY_BACKUP_DIR"
    mkdir -p "$(dirname "$INSTALLER_COPY")"
    
    chmod 755 "$INSTALL_DIR"
    chmod 755 "$CONFIG_DIR"
    chmod 755 "$LOG_DIR"
    
    log_success "Directories created"
}

# ============================================================
# The version and its settings
# ============================================================

# Every version has its own folder, and $INSTALL_DIR/publish points at the one that runs.
place_release() {
    RELEASE=$(jq -r .version "$RELEASE_DIR/release.json")
    VERSION_DIR="$INSTALL_DIR/publish.$RELEASE"
    if [ ! -d "$VERSION_DIR" ]; then
        mv -T "$RELEASE_DIR" "$VERSION_DIR"
        rm -rf "$INSTALL_DIR"/.release-*
    fi

    # Before there were releases, publish was a folder. Its path stays the same for the
    # Orchestrator that runs from it now.
    if [ -d "$INSTALL_DIR/publish" ] && [ ! -L "$INSTALL_DIR/publish" ]; then
        rm -rf "$INSTALL_DIR/publish.before-releases"
        mv "$INSTALL_DIR/publish" "$INSTALL_DIR/publish.before-releases"
        ln -s publish.before-releases "$INSTALL_DIR/publish"
    fi

    install -m 755 "$VERSION_DIR/server/decloud" /usr/local/bin/decloud
    install -m 755 "$VERSION_DIR/server/install.sh" "$INSTALLER_COPY"
    /usr/local/bin/decloud _can-run "$RELEASE"
}

# Before the running version is stopped: without its database, neither version would be healthy.
try_database() {
    log_step "Trying the database ..."
    if ! DATABASE="$MONGODB_URI" /usr/local/bin/decloud _try-database "$RELEASE"; then
        log_error "$RELEASE did not get through to the database, so it was not started. The server runs as before."
        log_info "If the database or the network has a problem, try again later. The address is MONGODB_URI in the settings file."
        exit 1
    fi
    log_success "The database answers"
}

# What the decloud command puts back if the version isn't healthy with the new settings.
keep_old_settings() {
    OLD_SETTINGS=$(mktemp -d /run/decloud-settings.XXXXXX)   # in memory, for root alone
    trap 'rm -rf "$OLD_SETTINGS"' EXIT
    local file
    for file in "$ENV_FILE" "$VERSION_DIR/appsettings.Production.json"; do
        [ ! -f "$file" ] || cp -p "$file" "$OLD_SETTINGS/"
    done
}

create_env_file() {
    log_step "Creating secure environment file..."
    
    # Create directory if needed
    mkdir -p "$CONFIG_DIR"
    
    # The payout contract is deployed once and its address lives only in this file,
    # so carry it over, unless the server moves to another chain.
    local payout_contract=""
    if grep -qsx "Payment__ChainId=$BLOCKCHAIN_CHAIN_ID" "$ENV_FILE"; then
        payout_contract=$(sed -n 's/^Payment__PayoutContractAddress=//p' "$ENV_FILE" | tail -1)
    fi

    # The copies of all VMs are locked for this key, so it must survive every update. A new
    # server gets one here. It is not shown: this output is often shared.
    COPY_PRIVATE_KEY=$(sed -n 's/^CopyKeys__PrivateKey=//p' "$ENV_FILE" 2>/dev/null | tail -1) || true # there is no file yet
    if [ -z "$COPY_PRIVATE_KEY" ]; then
        COPY_PRIVATE_KEY=$(openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 \
            | openssl pkcs8 -topk8 -nocrypt -outform DER | base64 -w0)
        if [ -z "$COPY_PRIVATE_KEY" ]; then
            log_error "The key for the copies of VMs could not be made"
            exit 1
        fi
        log_success "Made the key that opens the encrypted copies of VMs"
        # Here too, not only at the end: the installation may stop before that.
        log_warn "Keep a spare copy of CopyKeys__PrivateKey ($ENV_FILE) away from this server."
        log_warn "Without it, no VM can be rebuilt from its copies. Never change it."
    fi

    # Fingerprints of connected Google and GitHub accounts are made with this key. With a
    # new one, everybody could get the welcome credits a second time.
    local fingerprint_key
    fingerprint_key=$(sed -n 's/^SocialSignIn__FingerprintKey=//p' "$ENV_FILE" 2>/dev/null | tail -1) || true
    [ -n "$fingerprint_key" ] || fingerprint_key=$(openssl rand -base64 32)

    # A new file takes the place of the old one in one step. mktemp makes it readable for
    # root alone.
    local new
    new=$(mktemp "$ENV_FILE.XXXXXX")
    cat > "$new" << EOF
# =====================================================
# DeCloud Orchestrator Environment Variables
# =====================================================
# This file contains sensitive credentials and must be protected.
# Permissions: 600 (read/write by root only)
# Never commit this file to version control!
#
# Generated: $(date '+%Y-%m-%d %H:%M:%S')
# =====================================================

# =====================================================
# DATABASE
# =====================================================
ConnectionStrings__MongoDB=$MONGODB_URI

# =====================================================
# SECURITY
# =====================================================
Jwt__Key=$JWT_SECRET_KEY
Jwt__OldKeyForNodes=$OLD_JWT_KEY_FOR_NODES

# Opens the encrypted copies of all VMs. Without it, only the wallets of
# their owners can. Keep a spare copy away from this server.
CopyKeys__PrivateKey=$COPY_PRIVATE_KEY

# Google and GitHub accounts that customers connect. Without an id and a secret,
# the website doesn't offer it. The key must stay the same.
SocialSignIn__FingerprintKey=$fingerprint_key
SocialSignIn__google__ClientId=$GOOGLE_CLIENT_ID
SocialSignIn__google__ClientSecret=$GOOGLE_CLIENT_SECRET
SocialSignIn__github__ClientId=$GITHUB_CLIENT_ID
SocialSignIn__github__ClientSecret=$GITHUB_CLIENT_SECRET

# =====================================================
# ORCHESTRATOR PUBLIC URL
# Used by the cloud-init renderer (P2.4) to bake the
# orchestrator's public URL into tenant VM cloud-init.
# VMs use this URL to call back for heartbeats /
# dynamic variable polling.
# Same value as appsettings.Production.json's OrchestratorClient.BaseUrl
# — env var wins per ASP.NET Core config layering, kept in sync at
# install time. Edit this file post-install to override.
# =====================================================
OrchestratorClient__BaseUrl=${ORCHESTRATOR_URL_EFFECTIVE}

# =====================================================
# CLOUDFLARE (For DNS Management)
# =====================================================
Cloudflare__ApiToken=$CLOUDFLARE_TOKEN
Cloudflare__ZoneId=$CLOUDFLARE_ZONE_ID
CentralIngress__DnsApiToken=$CLOUDFLARE_TOKEN

# =====================================================
# PAYMENT SYSTEM (CRITICAL - KEEP SECURE)
# =====================================================

# Blockchain Configuration
Payment__ChainId=$BLOCKCHAIN_CHAIN_ID
Payment__RpcUrl=$BLOCKCHAIN_RPC_URL
Payment__CompanyWalletAddress=$COMPANY_WALLET_ADDRESS
Payment__FormerCompanyWallets=$FORMER_COMPANY_WALLETS
Payment__UsdcTokenAddress=$USDC_TOKEN_ADDRESS

# Orchestrator Wallet (for signing settlement transactions)
Payment__OrchestratorWalletAddress=$ORCHESTRATOR_WALLET_ADDRESS
Payment__OrchestratorPrivateKey=$ORCHESTRATOR_PRIVATE_KEY

# Confirmation and Settlement Settings
Payment__RequiredConfirmations=$REQUIRED_CONFIRMATIONS
Payment__MinSettlementAmount=$MIN_SETTLEMENT_AMOUNT
Payment__SettlementInterval=$(printf '%d.%02d:00:00' $((SETTLEMENT_INTERVAL_HOURS / 24)) $((SETTLEMENT_INTERVAL_HOURS % 24)))

# =====================================================
# NOTES
# =====================================================
# - Private key is NEVER stored in appsettings.json
# - This file is loaded by systemd service
# - Backup this file securely (encrypted)
# - Rotate credentials periodically, except the key for the copies of VMs
#   and SocialSignIn__FingerprintKey
EOF
    if [ -n "$payout_contract" ]; then
        printf '\n# Where suppliers withdraw their earnings (server/tools/deploy-payouts.mjs)\nPayment__PayoutContractAddress=%s\n' \
            "$payout_contract" >> "$new"
    fi

    # Settings that this version doesn't write but the old file has stay, so that an older
    # version still finds them after a revert.
    local name value kept=""
    while IFS='=' read -r name value; do
        [[ "$name" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] && [ -n "$value" ] || continue
        [ "$name" != Payment__PayoutContractAddress ] || continue   # decided above
        grep -q "^$name=" "$new" || kept+="$name=$value"$'\n'
    done < <(cat "$ENV_FILE" 2>/dev/null)
    [ -z "$kept" ] || printf '\n# From the file before\n%s' "$kept" >> "$new"
    mv "$new" "$ENV_FILE"
    log_success "Wrote $ENV_FILE (only root can read it)"
}

# Suppliers withdraw their earnings from the payout contract. It is deployed once.
setup_payout_contract() {
    ! grep -q "^Payment__PayoutContractAddress=0x" "$ENV_FILE" || return 0

    if [ "$ASSUME_YES" = false ] && [ -t 0 ]; then
        log_step "Payout contract ..."
        install_nodejs
        # Asks before it deploys anything.
        ! DECLOUD_ENV_FILE="$ENV_FILE" node "$VERSION_DIR/server/tools/deploy-payouts.mjs" || return 0
    fi
    log_warn "The server has no payout contract. Everything else works, but suppliers are"
    log_warn "not paid: what they earn stays owed to them. To deploy one later (needs Node.js 20):"
    log_warn "  sudo node $INSTALL_DIR/publish/server/tools/deploy-payouts.mjs && sudo decloud restart"
}

create_configuration() {
    log_step "Creating configuration..."
    
    # Create appsettings.Production.json (NO SECRETS)
    cat > "$VERSION_DIR/appsettings.Production.json" << EOF
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning",
      "Orchestrator": "Information"
    }
  },
  "AllowedHosts": "*",
  "Urls": "http://0.0.0.0:${API_PORT}",

  "OrchestratorClient": {
    "BaseUrl": "${ORCHESTRATOR_URL_EFFECTIVE}"
  },
  
  "ConnectionStrings": {
    "MongoDB": ""
  },
  
  "Jwt": {
    "Key": "",
    "Issuer": "decloud-orchestrator",
    "Audience": "decloud-users",
    "ExpiryMinutes": 1440
  },
  
  "Admin": {
    "WalletAddress": "${ORCHESTRATOR_WALLET_ADDRESS}"
  },
  
  "CentralIngress": {
    "Enabled": ${ENABLE_INGRESS},
    "BaseDomain": "${INGRESS_DOMAIN}",
    "OrchestratorDomain": "${ORCHESTRATOR_DOMAIN}",
    "CaddyAdminUrl": "http://localhost:2019",
    "AcmeEmail": "${CADDY_EMAIL}",
    "DnsProvider": "${DNS_PROVIDER}",
    "DefaultTargetPort": 80,
    "SubdomainPattern": "{name}",
    "AutoRegisterOnStart": true,
    "AutoRemoveOnStop": true
  },
  
  "WireGuard": {
    "Enabled": ${ENABLE_WIREGUARD}
  },
  
  "Payment": {
    "ChainId": "",
    "RpcUrl": "",
    "CompanyWalletAddress": "",
    "UsdcTokenAddress": "",
    "OrchestratorWalletAddress": "",
    "OrchestratorPrivateKey": "",
    "RequiredConfirmations": 0,
    "MinSettlementAmount": 0
  },

  "Pricing": {
    "FloorCpuPerHour": ${PRICING_FLOOR_CPU},
    "DefaultCpuPerHour": ${PRICING_DEFAULT_CPU},
    "FloorMemoryPerGbPerHour": ${PRICING_FLOOR_MEMORY},
    "DefaultMemoryPerGbPerHour": ${PRICING_DEFAULT_MEMORY},
    "FloorStoragePerGbPerHour": ${PRICING_FLOOR_STORAGE},
    "DefaultStoragePerGbPerHour": ${PRICING_DEFAULT_STORAGE},
    "FloorGpuVramPerGbPerHour": ${PRICING_FLOOR_GPU_VRAM},
    "DefaultGpuVramPerGbPerHour": ${PRICING_DEFAULT_GPU_VRAM},
    "FloorReplicationPerMbPerHour": ${PRICING_FLOOR_REPLICATION},
    "DefaultReplicationPerMbPerHour": ${PRICING_DEFAULT_REPLICATION},
    "BandwidthBasicPerHour": ${PRICING_BW_BASIC},
    "BandwidthStandardPerHour": ${PRICING_BW_STANDARD},
    "BandwidthPerformancePerHour": ${PRICING_BW_PERFORMANCE},
    "BandwidthUnmeteredPerHour": ${PRICING_BW_UNMETERED}
  }
}
EOF
    
    chmod 640 "$VERSION_DIR/appsettings.Production.json"
    log_success "Wrote the settings of $RELEASE"
}

create_systemd_service() {
    log_step "Creating systemd service..."
    
    cat > /etc/systemd/system/decloud-orchestrator.service << EOF
[Unit]
Description=DeCloud Orchestrator
After=network.target mongod.service
$([ "$INSTALL_CADDY" = true ] && echo "After=caddy.service")
$([ "$ENABLE_WIREGUARD" = true ] && echo "After=wg-quick@${WIREGUARD_INTERFACE}.service")
Wants=mongod.service
$([ "$INSTALL_CADDY" = true ] && echo "Requires=caddy.service")
$([ "$ENABLE_WIREGUARD" = true ] && echo "Wants=wg-quick@${WIREGUARD_INTERFACE}.service")

[Service]
Type=simple
User=root
WorkingDirectory=$INSTALL_DIR/publish
ExecStart=/usr/bin/dotnet $INSTALL_DIR/publish/Orchestrator.dll

# Environment configuration
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=DOTNET_ENVIRONMENT=Production

# Load secrets from environment file
EnvironmentFile=$ENV_FILE

Restart=always
RestartSec=10
StandardOutput=journal
StandardError=journal

# Security hardening
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=$LOG_DIR
ReadWritePaths=-/var/lib/caddy
ReadWritePaths=-/etc/wireguard

[Install]
WantedBy=multi-user.target
EOF
    
    systemctl daemon-reload
    log_success "Systemd service created with environment file support"
}

configure_firewall() {
    log_step "Configuring firewall..."
    
    if ! command -v ufw &> /dev/null; then
        log_info "Installing UFW..."
        quiet apt-get install -y -qq ufw
    fi
    
    # SSH first, or switching it on would shut you out
    ufw allow ssh > /dev/null 2>&1
    if ! ufw status | grep -q "Status: active"; then
        quiet ufw --force enable
    fi

    # With Caddy, clients use HTTPS on 443 and Caddy reaches the API on localhost,
    # so the API port stays closed. Without Caddy it is the only way in.
    if [ "$INSTALL_CADDY" = true ]; then
        ufw allow 80/tcp comment "Caddy HTTP" > /dev/null 2>&1
        ufw allow 443/tcp comment "Caddy HTTPS" > /dev/null 2>&1
    else
        ufw allow $API_PORT/tcp comment "DeCloud Orchestrator API" > /dev/null 2>&1
    fi
    
    # WireGuard port
    if [ "$ENABLE_WIREGUARD" = true ]; then
        ufw allow ${WIREGUARD_PORT}/udp comment "WireGuard Relay Tunnel" > /dev/null 2>&1
        log_info "Firewall: WireGuard port ${WIREGUARD_PORT}/udp allowed"
    fi
    
    log_success "Firewall configured"
}

start_network() {
    log_step "Starting Caddy and WireGuard..."
    
    # Start Caddy first. Not a restart: Caddy starts from the Caddyfile, which
    # has no central_ingress, so a restart would drop every live route. The
    # config it runs with is the Orchestrator's, refreshed when it restarts.
    if [ "$INSTALL_CADDY" = true ]; then
        systemctl enable caddy --quiet 2>/dev/null || true
        systemctl start caddy 2>/dev/null || true
        
        if systemctl is-active --quiet caddy; then
            log_success "Caddy started"
        else
            log_warn "Caddy failed to start - check: journalctl -u caddy"
        fi
        
        sleep 3
    fi
    
    # WireGuard should already be running from configure step
    if [ "$ENABLE_WIREGUARD" = true ]; then
        if systemctl is-active --quiet wg-quick@${WIREGUARD_INTERFACE}; then
            log_success "WireGuard interface active"
        else
            log_info "WireGuard interface will activate when first peer is added"
        fi
    fi
}

print_summary() {
    local site_url="$ORCHESTRATOR_URL_EFFECTIVE"
    [ "$INSTALL_CADDY" = true ] || site_url="http://$(hostname -I | awk '{print $1}'):${API_PORT}"

    echo ""
    log_success "DeCloud Orchestrator $RELEASE is running at $site_url"
    echo ""
    echo "  decloud status          what works and what does not"
    echo "  decloud update --check  is there something new?"
    echo "  decloud help            all commands, with examples"
    echo ""
    echo "  Settings:  $SETTINGS_FILE (then: sudo decloud install)"
    echo ""
    log_warn "CopyKeys__PrivateKey in $ENV_FILE opens the encrypted copies of all VMs."
    log_warn "If it is lost or changed, no VM can be rebuilt from the copies made with it. Keep a"
    log_warn "spare copy in a safe place away from this server, and share it with nobody. To see it:"
    log_warn "  sudo grep CopyKeys__PrivateKey $ENV_FILE"
    if [ -d "$INSTALL_DIR/DeCloud.Orchestrator" ]; then
        echo ""
        log_info "The server no longer builds the source code. Unless you keep something of your own"
        log_info "there, you can remove it:"
        log_info "  sudo rm -r $INSTALL_DIR/DeCloud.Orchestrator $INSTALL_DIR/Decloud.Shared"
    fi
}

# ============================================================
# Main
# ============================================================
main() {
    load_settings "$@"
    parse_args "$@"
    check_machine
    take_lock

    if [ -z "$RELEASE_DIR" ]; then
        init_logging
        install_dependencies
        install_cosign
        get_release
        exec bash "$RELEASE_DIR/server/install.sh" "$@" --release-dir "$RELEASE_DIR"
    fi

    trap 'rm -rf "$INSTALL_DIR"/.release-*' EXIT
    install_dependencies
    complete_settings
    check_resources
    check_mongodb
    check_cloudflare_token
    check_wireguard_params
    check_blockchain_config
    choose_jwt_secret

    install_cosign
    install_dotnet
    install_wireguard
    create_directories
    place_release
    try_database
    configure_wireguard_interface
    install_caddy
    configure_caddy
    install_fail2ban

    keep_old_settings
    create_configuration
    create_env_file
    setup_payout_contract
    create_systemd_service
    configure_firewall
    start_network
    systemctl enable decloud-orchestrator --quiet 2>/dev/null || true
    /usr/local/bin/decloud _activate "$RELEASE" "$OLD_SETTINGS"

    save_settings
    print_summary
}

main "$@"
