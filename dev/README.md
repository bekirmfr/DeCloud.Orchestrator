# Local test environment (dev/)

A throwaway DeCloud stack for testing before code reaches GitHub.
Design and reasoning: the project's design doc *Local test environment for DeCloud*.

Everything here is **local and disposable**: each run generates fresh keys, starts an
empty database and a fresh local chain, and never touches Amoy, Cloudflare or real DNS.

## Layout

The three repositories must sit side by side, with Shared's folder named `Decloud.Shared`
(the project files reference `../../../Decloud.Shared`):

```
work/
  DeCloud.Orchestrator/
  DeCloud.NodeAgent/
  Decloud.Shared/
```

## Pieces

| Path | What it is |
|---|---|
| `chain/` | Foundry project that deploys a test-only `MockUSDC` and the real `contracts/DeCloudEscrow.sol` to a local Anvil chain. `chain/deploy.sh` refuses any RPC endpoint that is not Anvil. |

More pieces (compose stack, simulated nodes, scenario tests) follow in later changes.

## Deploying the contracts by hand

Needs [Foundry](https://book.getfoundry.sh/) (`anvil`, `forge`, `cast`).

```bash
anvil --chain-id 80002 --block-time 1 &          # local chain
cd dev/chain
DEPLOYER_PRIVATE_KEY=$(cast wallet new --json | jq -r '.[0].private_key') \
ORCHESTRATOR_ADDRESS=<the orchestrator wallet address> \
./deploy.sh                                       # writes dev/chain/deployed.env
```

`deployed.env` holds `CHAIN_ID`, `USDC_ADDRESS` and `ESCROW_ADDRESS`. It is ignored by git
(`*.env` in the repository's `.gitignore`).

## Building the Orchestrator image

```bash
docker build --build-context shared=../Decloud.Shared -t decloud-orchestrator .
```
