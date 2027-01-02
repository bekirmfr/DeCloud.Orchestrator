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
| caddy | https://127.0.0.1:8443 | the web server in front of the VMs' addresses (`<name>.vms.localhost`, with its own test certificates) |
| accounts | inside only | stands in for Google and GitHub when a customer connects an account (`accounts.py`) |
| node-1, node-2 | http://127.0.0.1:5101, :5102 | the real NodeAgent with fake VMs, built from `../DeCloud.NodeAgent` (`tests/DeCloud.NodeAgent.SimHost`) |
| anvil | http://127.0.0.1:8545 | local chain, id 80002 |
| mongo | (internal) | empty on every start, kept in memory |

## What is real and what is not

Real: the Orchestrator, the NodeAgent code (registration with a signed declaration,
heartbeats, login, obligations, system templates, artifact downloads), MongoDB, Caddy with the
routes that the Orchestrator gives it, and the
real `DeCloudPayouts` contract on a local chain. The system templates and DHT binary come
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
with what the payout contract added, for a running VM, a paid template (its author also
withdraws), a server key that is taken away before the settlement is mined, and an emergency
stop. New earnings wait 24 hours, so the tests move the chain's clock. The deployer's
throwaway wallet plays the company wallet, which owns the contract and pays the withdrawals.

The contract has its own tests (`chain/test`): every rule, random series of calls checked
against simple books, and attacks. They run without the stack:

```bash
docker build --build-context contracts=contracts -t decloud-devchain:dev dev/chain
docker run --rm decloud-devchain:dev forge test
```

The contract is also checked with [Slither](https://github.com/crytic/slither), which must
report nothing. With solc 0.8.24 on the PATH and the libraries fetched:

```bash
cd contracts && slither DeCloudPayouts.sol --filter-paths lib/ --solc-args "--allow-paths .." \
  --solc-remaps "@openzeppelin/contracts/=../dev/chain/lib/openzeppelin-contracts/contracts/"
```

### Recipes: testing one area

A recipe is the tests of one area plus the smallest environment that can prove them. A
label on the test class (`[Trait("Recipe", "billing")]`) puts it in one. Pull requests always
run everything; recipes are for working on one area. On GitHub: Actions, *stack-tests*, Run workflow.

| `dev/decloud-dev test ...` | What it covers | Tests take about |
|---|---|---|
| `security` | sign-in, node tokens, which country a node is in, who may open a VM's terminal and files | 1 min |
| `ops` | buying credits, creating, restarting and deleting a VM, templates, a VM its node lost | 3 min |
| `copies` | confirmed copies, rebuilding a lost VM | 12 min |
| `migration` | moving a VM, and its web address, to another node: by itself, on its owner's word, cancelled, with the new node lost | 9 min |
| `export` | the image of a VM reaches only its owner, whole or in parts, and not while the VM is held | 1 min |
| `snapshots` | what a snapshot costs, going back to it, a new VM from it after the first is deleted, and that nobody else can use it | 2 min |
| `upgrades` | a VM brought to a newer version of its template: through several versions, without a second fee, back to its old disk if a script or a service fails, and only by its owner | 3 min |
| `billing` | running time, copies, low credit, stop at zero, how much credit a new VM needs | 8 min |
| `solutions` | several VMs together: rules between them, the dry run, credit for all of them, what is wrong with a solution, applying it, VMs of a lost node that have to stay together | 10 min |
| `settlement` | payouts on the local chain, and the payout contract's own tests | 4 min |

The scenario tests refuse to run unless the orchestrator is on this machine and the chain is Anvil.
They are not in `Orchestrator.sln` on purpose: they need the stack running. Pass a
filter like any `dotnet test`: `dev/decloud-dev test --filter credits`.

## Network lab

`lab/lab.sh` adds real nodes with real VMs (libvirt, KVM), a real relay and a NAT box like a
carrier's. It covers only essential security and operations that the simulated stack can't
prove. On GitHub: Actions, *network-lab*, Run workflow, before a node release. On your own
machine (needs `/dev/kvm`): `dev/decloud-dev up`, then `dev/lab/lab.sh up <recipe>`, one recipe for each fresh stack.
To test a block store that isn't released yet, give its branch as `builds_ref` (on your own machine: have DeCloud.Builds next to this repository).

| Recipe | What it proves |
|---|---|
| `isolation` | no way to a node around its tunnel; the relay's API closed to the internet; a customer's VM can't use the node program, read the store's key or blocks, borrow another address, reach a VM's screen, or get into DeCloud's private network; a node can't read the status pages of another node's system VMs |
| `network` | a VM behind the tunnel; the relay is lost, replaced, and silent for good (the node moves to another) |
| `lost-node` | a node dies; its VM is rebuilt from its copy with every file the same, and a second VM that has to stay with it comes back on the same node |
| `migration` | a VM is restarted while it is copied (and its node confirms it), and moves to another node with every file and its last change the same; it grows on its own node and once more in the move, and the system inside uses the new cores, memory and disk; a cancelled move leaves it running; it comes back when the new node dies on the way |
| `security` | attacks from the internet: no path through a VM's web address (".." in six spellings) leads to the node's commands, its SSH signing, another customer's site or another port; a visitor can't bring a key; the node's API refuses the internet; a node set up the old way stops letting certificates log in to it, and signs nothing; a caller who arrives from 127.0.0.1 (through a forward on the node) is not the node's own machine, the node's tools come through a socket only root opens, and the web dashboard opens for the owner's wallet signature and only to look |
| `ssh-keys` | a VM with "SSH key only" on every system we offer: from the internet the owner's key opens it and the password doesn't, from its own node the password still does; behind a relay and on a public node, after a restart and after a move |
| `export` | the image of a running and of a stopped VM, downloaded with a break, starts on plain QEMU with every file the same and a network; the VM keeps running and loses nothing it wrote meanwhile |
| `snapshots` | a snapshot of a VM that runs and writes; files are deleted, and the VM goes back with every file the same; a second snapshot costs only what changed; new VMs from the first, next to the VM and after it was deleted, have every file the same and are machines of their own |
| `copy-encryption` | a node can't read the copies it keeps; the orchestrator opens them for a move; when its own key is lost, only the owner's wallet brings the VM back |
| `system-vm-update` | system VMs change version only while their node is logged out; a store and a relay in a bad version give way to the old one, with every block; a customer's port behind the relay comes back; a customer's VM can't get the keys meanwhile; after a restart that breaks the VM network (as WSL does), a node starts its system VMs again and replaces none; `decloud system-vms check` finds all well before that and names the restart after it |
| `lines` | private connections: a VM of each system we offer reaches a database VM, on the same node and through the relay, only on its port and with a login of its own; again after a restart and after the database VM moved; nothing is left once they are removed |
| `upgrade` | a VM is brought to a newer version of its template while the program of its node restarts, and the script runs once; a script that fails after deleting files, and a VM that doesn't start any more, both end with the old disk and every file the same |
| `busy-disk` | a customer's VM that writes without a break stays within its disk limit, and the VM next to it still saves quickly; the busy VM is copied all the same, also with more unsaved data than its limit lets out in time, and has its limit again afterwards |
| `busy-line` | on a line of 60 Mbps, a VM never gets more than its network plan, in either direction; next to a VM that takes all it can get over 16 connections, another still gets its part, and doesn't without the sharing; the limits are back after the node's program restarts; when the line drops to 10 Mbps and is back at 60, the node finds out by itself and still shares it fairly |

## Safety

- Every `up` generates new keys (orchestrator wallet, deployer, both node operators) and
  a new JWT secret into `dev/.run/stack.env` (mode 600, ignored by git). `down` deletes it.
- Nothing reads your `appsettings.*.json`, user-secrets or `install.env`; the images do not
  contain them (`.dockerignore`).
- The orchestrator only talks to the local chain; Cloudflare is off, and Caddy makes its own
  certificates for names that exist on this machine only.
- `deploy.sh` refuses any chain that is not Anvil.
- A plain `docker compose up` without the script refuses to start (missing keys).

## Pieces

| Path | What it is |
|---|---|
| `decloud-dev` | the script above |
| `compose.yml` | the stack; start it through `decloud-dev`, which supplies the keys |
| `chain/` | Foundry project that deploys a test-only `MockUSDC` and the real `contracts/DeCloudPayouts.sol` to a local Anvil chain. `chain/deploy.sh` refuses any RPC endpoint that is not Anvil. |
| `chain/Dockerfile` | the `anvil` and `deploy` image: Foundry, solc and OpenZeppelin pinned by SHA-256, nothing downloaded at run time (amd64 only) |
| `lab/` | the network lab |
| `../tests/DeCloud.Scenarios` | the scenario tests |

## Deploying the contracts by hand

Needs [Foundry](https://book.getfoundry.sh/) (`anvil`, `forge`, `cast`).

```bash
anvil --chain-id 80002 --block-time 1 &          # local chain
cd dev/chain
DEPLOYER_PRIVATE_KEY=$(cast wallet new --json | jq -r '.[0].private_key') \
ORCHESTRATOR_ADDRESS=<the orchestrator wallet address> \
./deploy.sh                                       # writes dev/chain/deployed.env
```

`deployed.env` holds `CHAIN_ID` and the addresses of the contracts and the company wallet. It is ignored by git
(`*.env` in the repository's `.gitignore`).

## Building the Orchestrator image

```bash
docker build --build-context shared=../Decloud.Shared -t decloud-orchestrator .
```
