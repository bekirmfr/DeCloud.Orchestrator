#!/usr/bin/env bash
# =============================================================================
# Deploy MockUSDC + DeCloudPayouts + DeCloudEscrow to the throwaway local dev chain (Anvil).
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
#   ORCHESTRATOR_ADDRESS  address that adds earnings to the payout contract (required)
#   OUT_FILE              where to write the result (default ./deployed.env)
#
# The deployer also plays the company wallet: customers buy credits by sending
# USDC to it, it owns the payout contract, and payees are paid from it. The old
# escrow is still deployed because the orchestrator carries balances over from it.
#
# Output: OUT_FILE with PAYOUTS_ADDRESS, ESCROW_ADDRESS, USDC_ADDRESS,
#         COMPANY_WALLET_ADDRESS, CHAIN_ID, in KEY=value form.
# Needs: forge, cast (Foundry), git.
# =============================================================================
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RPC_URL="${RPC_URL:-http://127.0.0.1:8545}"
OUT_FILE="${OUT_FILE:-$HERE/deployed.env}"
: "${DEPLOYER_PRIVATE_KEY:?DEPLOYER_PRIVATE_KEY is required}"
: "${ORCHESTRATOR_ADDRESS:?ORCHESTRATOR_ADDRESS is required}"

# The same versions as in the Dockerfile.
OZ_VERSION="5.6.1"
FORGE_STD_VERSION="1.11.0"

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
if ! grep -qs "\"version\": \"$OZ_VERSION\"" lib/openzeppelin-contracts/contracts/package.json; then
    rm -rf lib/openzeppelin-contracts
    git clone --quiet --depth 1 --branch "v$OZ_VERSION" \
        https://github.com/OpenZeppelin/openzeppelin-contracts.git lib/openzeppelin-contracts
fi
# For the contract tests (forge test).
if [ ! -d lib/forge-std ]; then
    git clone --quiet --depth 1 --branch "v$FORGE_STD_VERSION" \
        https://github.com/foundry-rs/forge-std.git lib/forge-std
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

# At most 1000 USDC can be withdrawn per day.
PAYOUTS_ADDRESS="$(deploy ../../contracts/DeCloudPayouts.sol:DeCloudPayouts \
    "$USDC_ADDRESS" "$DEPLOYER_ADDRESS" "$ORCHESTRATOR_ADDRESS" 1000000000)"
[ -n "$PAYOUTS_ADDRESS" ] || { echo "deploy.sh: DeCloudPayouts deployment failed" >&2; exit 1; }

# ── 4. The company wallet: 1,000,000 test USDC, all approved for payouts ─────
FLOAT=1000000000000
send() {  # <contract> <signature> [args...]
    cast send "$@" --rpc-url "$RPC_URL" --private-key "$DEPLOYER_PRIVATE_KEY" >/dev/null
}
send "$USDC_ADDRESS" "faucet(address,uint256)" "$DEPLOYER_ADDRESS" "$FLOAT"
send "$USDC_ADDRESS" "approve(address,uint256)" "$PAYOUTS_ADDRESS" "$FLOAT"

cat > "$OUT_FILE" <<EOF
CHAIN_ID=$CHAIN_ID
USDC_ADDRESS=$USDC_ADDRESS
PAYOUTS_ADDRESS=$PAYOUTS_ADDRESS
ESCROW_ADDRESS=$ESCROW_ADDRESS
COMPANY_WALLET_ADDRESS=$DEPLOYER_ADDRESS
EOF
echo "deploy.sh: MockUSDC=$USDC_ADDRESS DeCloudPayouts=$PAYOUTS_ADDRESS DeCloudEscrow=$ESCROW_ADDRESS (chain $CHAIN_ID) -> $OUT_FILE"
