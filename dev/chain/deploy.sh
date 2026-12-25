#!/usr/bin/env bash
# =============================================================================
# Deploy MockUSDC + DeCloudEscrow to the throwaway local dev chain (Anvil).
#
# Local only. Before sending anything, the script asks the RPC endpoint for
# `anvil_nodeInfo`, a method only Anvil answers. Any real network (Amoy,
# mainnet, a public RPC) fails that check and nothing is deployed.
#
# Inputs (environment):
#   RPC_URL               Anvil endpoint            (default http://127.0.0.1:8545)
#   DEPLOYER_PRIVATE_KEY  throwaway key that deploys (required). The script funds
#                         it with test ETH itself (anvil_setBalance), so a freshly
#                         generated key works.
#   ORCHESTRATOR_ADDRESS  address authorized to settle on the escrow (required)
#   OUT_FILE              where to write the result (default ./deployed.env)
#
# The deployer also plays the company wallet: customers buy credits by sending
# USDC to it, and it keeps a float in the escrow that payouts are taken from.
#
# Output: OUT_FILE with ESCROW_ADDRESS, USDC_ADDRESS, COMPANY_WALLET_ADDRESS,
#         CHAIN_ID, in KEY=value form.
# Needs: forge, cast (Foundry), git.
# =============================================================================
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RPC_URL="${RPC_URL:-http://127.0.0.1:8545}"
OUT_FILE="${OUT_FILE:-$HERE/deployed.env}"
: "${DEPLOYER_PRIVATE_KEY:?DEPLOYER_PRIVATE_KEY is required}"
: "${ORCHESTRATOR_ADDRESS:?ORCHESTRATOR_ADDRESS is required}"

# OpenZeppelin version the escrow is written against (Ownable(msg.sender) = v5).
OZ_TAG="v5.0.2"

# ── 1. Refuse anything that is not a local Anvil chain ───────────────────────
if ! cast rpc --rpc-url "$RPC_URL" anvil_nodeInfo >/dev/null 2>&1; then
    echo "deploy.sh: $RPC_URL is not an Anvil dev chain (anvil_nodeInfo failed). Refusing to deploy." >&2
    exit 1
fi
CHAIN_ID="$(cast chain-id --rpc-url "$RPC_URL")"

# Fund the deployer, and the orchestrator, which pays the gas of settlements,
# with test ETH (Anvil-only RPC; 1000 ETH each).
DEPLOYER_ADDRESS="$(cast wallet address "$DEPLOYER_PRIVATE_KEY")"
cast rpc --rpc-url "$RPC_URL" anvil_setBalance "$DEPLOYER_ADDRESS" 0x3635c9adc5dea00000 >/dev/null
cast rpc --rpc-url "$RPC_URL" anvil_setBalance "$ORCHESTRATOR_ADDRESS" 0x3635c9adc5dea00000 >/dev/null

# ── 2. Dependencies (pinned, fetched once into the git-ignored lib/) ─────────
cd "$HERE"
if [ ! -d lib/openzeppelin-contracts ]; then
    git clone --quiet --depth 1 --branch "$OZ_TAG" \
        https://github.com/OpenZeppelin/openzeppelin-contracts.git lib/openzeppelin-contracts
fi

# ── 3. Deploy ────────────────────────────────────────────────────────────────
deploy() {  # <contract path:name> [constructor args...]
    local target="$1"; shift
    local args=()
    [ $# -gt 0 ] && args=(--constructor-args "$@")
    forge create "$target" --rpc-url "$RPC_URL" --private-key "$DEPLOYER_PRIVATE_KEY" \
        --broadcast --json "${args[@]}" \
        | tr -d " \n" \
        | sed -n 's/.*"deployedTo":"\(0x[0-9a-fA-F]\{40\}\)".*/\1/p'
}

USDC_ADDRESS="$(deploy src/MockUSDC.sol:MockUSDC)"
[ -n "$USDC_ADDRESS" ] || { echo "deploy.sh: MockUSDC deployment failed" >&2; exit 1; }

ESCROW_ADDRESS="$(deploy ../../contracts/DeCloudEscrow.sol:DeCloudEscrow "$USDC_ADDRESS" "$ORCHESTRATOR_ADDRESS")"
[ -n "$ESCROW_ADDRESS" ] || { echo "deploy.sh: DeCloudEscrow deployment failed" >&2; exit 1; }

# ── 4. The company wallet's float: 1,000,000 test USDC in the escrow ─────────
FLOAT=1000000000000
send() {  # <contract> <signature> [args...]
    cast send "$@" --rpc-url "$RPC_URL" --private-key "$DEPLOYER_PRIVATE_KEY" >/dev/null
}
send "$USDC_ADDRESS" "faucet(address,uint256)" "$DEPLOYER_ADDRESS" "$FLOAT"
send "$USDC_ADDRESS" "approve(address,uint256)" "$ESCROW_ADDRESS" "$FLOAT"
send "$ESCROW_ADDRESS" "deposit(uint256)" "$FLOAT"

cat > "$OUT_FILE" <<EOF
CHAIN_ID=$CHAIN_ID
USDC_ADDRESS=$USDC_ADDRESS
ESCROW_ADDRESS=$ESCROW_ADDRESS
COMPANY_WALLET_ADDRESS=$DEPLOYER_ADDRESS
EOF
echo "deploy.sh: MockUSDC=$USDC_ADDRESS DeCloudEscrow=$ESCROW_ADDRESS (chain $CHAIN_ID) -> $OUT_FILE"
