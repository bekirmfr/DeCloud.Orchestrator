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

## Quick start

Needs Docker (with compose v2.20 or newer), `curl` and `openssl`. On Windows, run it
from WSL.

```bash
dev/decloud-dev up       # build, start, deploy, register and evaluate two nodes
dev/decloud-dev test     # scenario tests against the running stack (needs the .NET 8 SDK)
dev/decloud-dev status   # containers, and the nodes as the orchestrator lists them
dev/decloud-dev logs orchestrator node-1
dev/decloud-dev down     # stop and delete everything, keys included
```

`up` always starts from nothing and ends when both simulated nodes are scheduling-ready.
The first run builds three images and takes a few minutes; later runs take about a minute.

| Service | Address (this machine only) | What it is |
|---|---|---|
| orchestrator | http://127.0.0.1:5050 | this repository, built from your working copy |
| node-1, node-2 | http://127.0.0.1:5101, :5102 | the real NodeAgent with fake VMs, built from `../DeCloud.NodeAgent` (`tests/DeCloud.NodeAgent.SimHost`) |
| anvil | http://127.0.0.1:8545 | local chain, id 80002 |
| mongo | (internal) | empty on every start, kept in memory |

## What is real and what is not

Real: the Orchestrator, the NodeAgent code (registration with a signed declaration,
heartbeats, login, obligations, system templates, artifact downloads), MongoDB, and the
real `DeCloudEscrow` contract on a local chain. The system templates and DHT binary come
from DeCloud.Builds on GitHub, verified as in production, so `up` needs internet access.

Simulated: VMs (they "boot" in a few seconds and report ready), node hardware, and all
host networking. Simulated nodes take the DHT and BlockStore obligations; Relay needs a
real VM. They report made-up disk blocks and name each other as the holders of the copies, so confirming and billing replication
can be tested, but no block is stored or moved. See
`tests/DeCloud.NodeAgent.SimHost/README.md` in the NodeAgent repository.

## Scenario tests

`tests/DeCloud.Scenarios` (xUnit) drives the running stack from the outside, the way a
tenant's browser and wallet do: a brand-new wallet signs in with Sign-In With Ethereum,
accepts the ToS, gets test USDC from the MockUSDC faucet, buys credits with it (a transfer to the company wallet),
creates a VM, waits for it to run on a simulated node, and deletes it. Each test uses its
own fresh wallet, so tests don't depend on each other or on order.

The stack bills and settles every few seconds, however little is owed (production settings
are in `appsettings.json`). The settlement tests compare what the orchestrator calls settled
with what the escrow contract paid, for a running VM, a paid template, and a float that is
taken out before the settlement is mined. Payees are paid from the company wallet's float in
the escrow, which `chain/deploy.sh` puts there; the deployer's throwaway wallet plays the company.

They refuse to run unless the orchestrator is on this machine and the chain is Anvil.
They are not in `Orchestrator.sln` on purpose: they need the stack running. Pass a
filter like any `dotnet test`: `dev/decloud-dev test --filter credits`.

## Safety

- Every `up` generates new keys (orchestrator wallet, deployer, both node operators) and
  a new JWT secret into `dev/.run/stack.env` (mode 600, ignored by git). `down` deletes it.
- Nothing reads your `appsettings.*.json`, user-secrets or `install.env`; the images do not
  contain them (`.dockerignore`).
- The orchestrator only talks to the local chain; ingress and Cloudflare are off.
- `deploy.sh` refuses any chain that is not Anvil.
- A plain `docker compose up` without the script refuses to start (missing keys).

## Pieces

| Path | What it is |
|---|---|
| `decloud-dev` | the script above |
| `compose.yml` | the stack; start it through `decloud-dev`, which supplies the keys |
| `chain/` | Foundry project that deploys a test-only `MockUSDC` and the real `contracts/DeCloudEscrow.sol` to a local Anvil chain. `chain/deploy.sh` refuses any RPC endpoint that is not Anvil. |
| `chain/Dockerfile` | the `anvil` and `deploy` image: Foundry, solc and OpenZeppelin pinned by SHA-256, nothing downloaded at run time (amd64 only) |
| `../tests/DeCloud.Scenarios` | the scenario tests |

CI follows in a later change.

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
