#!/usr/bin/env bash
# =============================================================================
# Network lab (TEST ONLY): a relay node and a node behind CGNAT, for real.
#
#   orchestrator  the dev stack's, also on the lab internet, with WireGuard
#   node A        198.51.100.21  public: real NodeAgent, libvirt, KVM; runs
#                 the relay VM (and its DHT/BlockStore VMs)
#   NAT box       198.51.100.30 / 100.64.1.2  masquerades the carrier network
#                 and drops new inbound connections, like a carrier's CGNAT
#   node B        100.64.1.21  behind the NAT box: real NodeAgent, libvirt, KVM
#   node C        198.51.100.22  public, from check 8 on: a second relay
#
#   dev/decloud-dev up        first, the usual stack
#   dev/lab/lab.sh            then this; needs /dev/kvm and WireGuard in the kernel
#   dev/lab/lab.sh migration  or this: only the set-up (checks 1 to 4), then a
#                             running VM migrated between nodes A and B
#   dev/lab/lab.sh logs       nodes, VMs, tunnels
#   dev/lab/lab.sh down       remove the lab (then dev/decloud-dev down)
#
# Like the stack, every run starts from nothing: fresh operator keys (kept in
# dev/.run/lab.env, mode 600), machine ids, SSH CAs and WireGuard keys. Nothing
# reads your own settings, and the nodes talk only to the local orchestrator.
# =============================================================================
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEV="$(cd "$HERE/.." && pwd)"
ROOT="$(cd "$DEV/../.." && pwd)"
RUN_DIR="$DEV/.run"
LAB_ENV="$RUN_DIR/lab.env"
ORCH_URL="http://127.0.0.1:5050"
LAB_ORCH_URL="http://198.51.100.10:5000"
IMAGE=decloud-labnode:dev
NET_INTERNET=decloud-lab-internet
NET_CARRIER=decloud-lab-carrier
NAT=decloud-lab-nat
NAT_PUBLIC_IP=198.51.100.30
NAT_CARRIER_IP=100.64.1.2
NODE_A=decloud-lab-node-a
NODE_B=decloud-lab-node-b
NODE_C=decloud-lab-node-c
ORCH=decloud-dev-orchestrator-1
MONGO=decloud-dev-mongo-1

say() { printf '\033[1m==> %s\033[0m\n' "$*"; }
die() { printf 'lab: %s\n' "$*" >&2; exit 1; }
# On the host network, to reach the dev chain at 127.0.0.1:8545 as the stack tests do.
cast() { docker run --rm --network host --entrypoint cast decloud-devchain:dev "$@"; }
RPC=http://127.0.0.1:8545
lab_compose() {
    docker compose -f "$DEV/compose.yml" -f "$HERE/compose.lab.yml" \
        --env-file "$RUN_DIR/stack.env" "$@"
}

wait_for() {
    local limit="$1" what="$2"; shift 2
    local start=$SECONDS
    until "$@"; do
        (( SECONDS - start < limit )) || die "timed out after ${limit}s waiting for $what (see: dev/lab/lab.sh logs)"
        sleep 5
    done
}

node_entry() { curl -fsS "$ORCH_URL/api/nodes/search" 2>/dev/null | sed 's/},{/},\n{/g' | grep "\"operatorName\":\"$1\""; }
registered() { node_entry "$1" >/dev/null; }
ready() { node_entry "$1" | grep -q '"schedulingReady":true'; }
systemd_up() { docker exec "$1" systemctl is-active --quiet libvirtd 2>/dev/null; }

# start_node <container> <name> <network> <ip> <public ip>: a real node, set up
# as install.sh and 'decloud register' would, with its agent not yet started.
start_node() {
    local c="$1" name="$2" net="$3" ip="$4" public_ip="$5"
    local key wallet
    key="0x$(openssl rand -hex 32)"
    (umask 077; echo "${name//-/_}_PRIVATE_KEY=$key" >> "$LAB_ENV")
    wallet="$(cast wallet address --private-key "$key")"

    # Privileged: libvirt needs to create bridges, iptables rules and cgroups
    # for its VMs. Only for this test container, on a disposable machine.
    # Public DNS servers, since node B's only way out is the NAT box.
    docker run -d --name "$c" --hostname "$name" \
        --privileged --device /dev/kvm \
        --tmpfs /run --tmpfs /run/lock \
        --dns 1.1.1.1 --dns 8.8.8.8 \
        --network "$net" --ip "$ip" \
        "$IMAGE" >/dev/null
    wait_for 120 "systemd and libvirtd in $name" systemd_up "$c"
    docker exec "$c" virsh net-autostart default >/dev/null
    docker exec "$c" virsh net-start default >/dev/null 2>&1 || true

    docker exec "$c" sh -c 'tr -d - </proc/sys/kernel/random/uuid >/etc/machine-id'
    docker exec "$c" ssh-keygen -q -t ed25519 -f /etc/ssh/decloud_ca -N "" -C "DeCloud SSH CA"
    # public_ip: the address the internet sees this node at. Node A's own,
    # node B's NAT box's (so node B sees that it is behind NAT).
    docker exec -i "$c" sh -c 'umask 077; cat >/etc/decloud/settings.json' <<EOF
{
  "version": 1,
  "orchestrator_url": "$LAB_ORCH_URL",
  "wallet": "$wallet",
  "name": "$name",
  "country": "ZZ",
  "region": "default",
  "zone": "default",
  "public_ip": "$public_ip"
}
EOF

    # The signed node declaration, the same message 'decloud register' signs
    # (see DeCloud.NodeAgent/tests/DeCloud.NodeAgent.SimHost/OperatorDeclaration.cs).
    local tos machine_id message signature
    tos="$(curl -fsS "$ORCH_URL/api/tos")"
    machine_id="$(docker exec "$c" cat /etc/machine-id)"
    message="DeCloud Node Declaration

Country:    ZZ
Region:     default
Machine ID: $machine_id
Wallet:     $wallet
Terms of Service version: $(jq -r '(.data // .).version' <<<"$tos")
Terms of Service hash: $(jq -r '(.data // .).hash' <<<"$tos")
Timestamp:  $(date -u +%Y-%m-%dT%H:%M:%SZ)

This signature attests that the operator of this wallet declares
the above DeCloud node to be located in the stated country and
network region, and that the operator has read and accepts the
DeCloud Terms of Service identified above. The orchestrator will
use this declaration for jurisdictional placement of tenant
workloads."
    signature="$(cast wallet sign --private-key "$key" "$message")"
    jq -n --arg w "$wallet" --arg s "$signature" --arg m "$message" \
          --arg id "$machine_id" --argjson t "$(date +%s)" \
          '{walletAddress:$w, signature:$s, message:$m, timestamp:$t, machineId:$id}' \
        | docker exec -i "$c" sh -c 'umask 077; cat >/etc/decloud/pending-auth'
}

start_agent() {
    docker exec "$1" systemctl start decloud-node-agent
    wait_for 300 "$2 to register" registered "$2"
    # What 'decloud evaluate' does, on the node itself.
    docker exec "$1" curl -fsS -X POST -H 'Content-Type: application/json' -d '{}' \
        http://127.0.0.1:5100/api/orchestrator/evaluate >/dev/null \
        || die "evaluate failed on $2"
}

# The checks read what the nodes and the orchestrator report.
# WireGuard peer with a handshake in the last 3 minutes.
handshake() { docker exec "$1" wg show "$2" latest-handshakes 2>/dev/null | awk -v now="$(date +%s)" '$2 > 0 && now - $2 < 180 {ok=1} END {exit !ok}'; }
tunnel_ip_b() { docker exec "$NODE_B" ip -4 -o addr show wg-relay 2>/dev/null | awk '{print $4}' | cut -d/ -f1; }
# A TCP connection to node B's agent HTTPS port (5443) within 5 seconds.
agent_answers() { docker exec "$ORCH" timeout 5 bash -c "exec 3<>/dev/tcp/$1/5443" 2>/dev/null; }

# --- A tenant, as tests/DeCloud.Scenarios/Tenant.cs does it: Sign-In With
# Ethereum, ToS acceptance, test USDC into the real escrow contract.
api() { # api <method> <path> [json]: the tenant's call, prints the "data" field
    local out
    out="$(curl -sS -X "$1" "$ORCH_URL$2" -H "Authorization: Bearer $TENANT_TOKEN" \
        -H 'Content-Type: application/json' ${3:+-d "$3"})" || return 1
    jq -e '.success' <<<"$out" >/dev/null 2>&1 || { echo "lab: $1 $2 answered: $out" >&2; return 1; }
    jq '.data' <<<"$out"
}

# Signs in with the tenant's key. It lasts an hour.
sign_in() {
    local chain_id nonce message signature
    chain_id="$(curl -fsS "$ORCH_URL/api/payment/deposit-info" | jq -r '.data.chainId')"
    nonce="$(curl -fsS "$ORCH_URL/api/auth/nonce" | jq -r '.data.nonce')"
    message="${ORCH_URL#http://} wants you to sign in with your Ethereum account:
$TENANT

Sign in to DeCloud (network lab)

URI: $ORCH_URL
Version: 1
Chain ID: $chain_id
Nonce: $nonce
Issued At: $(date -u +%Y-%m-%dT%H:%M:%S.000Z)"
    signature="$(cast wallet sign --private-key "$TENANT_KEY" "$message")"
    TENANT_TOKEN="$(jq -n --arg w "$TENANT" --arg m "$message" --arg s "$signature" --argjson t "$(date +%s)" \
            '{walletAddress:$w, message:$m, signature:$s, timestamp:$t}' \
        | curl -fsS -X POST "$ORCH_URL/api/auth/wallet" -H 'Content-Type: application/json' -d @- \
        | jq -r '.data.accessToken')"
    [ -n "$TENANT_TOKEN" ] && [ "$TENANT_TOKEN" != null ] || die "tenant sign-in failed"
}

new_tenant() {
    local info signature tos version hash ts
    TENANT_KEY="0x$(openssl rand -hex 32)"
    (umask 077; echo "TENANT_PRIVATE_KEY=$TENANT_KEY" >> "$LAB_ENV")
    TENANT="$(cast wallet address --private-key "$TENANT_KEY")"
    info="$(curl -fsS "$ORCH_URL/api/payment/deposit-info" | jq '.data')"
    sign_in

    tos="$(api GET /api/tos)"; version="$(jq -r .version <<<"$tos")"; hash="$(jq -r .hash <<<"$tos")"; ts="$(date +%s)"
    signature="$(cast wallet sign --private-key "$TENANT_KEY" "DeCloud Terms of Service Acceptance
Wallet: $TENANT
Version: $version
Hash: $hash
Timestamp: $ts")"
    api POST /api/tos/accept "$(jq -n --arg v "$version" --arg h "$hash" --arg s "$signature" --argjson t "$ts" \
        '{version:$v, hash:$h, timestamp:$t, signature:$s}')" >/dev/null || die "ToS acceptance failed"

    # 25 test USDC (6 decimals) of credits, and gas money (anvil only).
    local usdc company amount=25000000
    usdc="$(jq -r '.usdcTokenAddress' <<<"$info")"; company="$(jq -r '.companyWalletAddress' <<<"$info")"
    cast rpc --rpc-url "$RPC" anvil_setBalance "$TENANT" 0x3635c9adc5dea00000 >/dev/null
    cast send -q --rpc-url "$RPC" --private-key "$TENANT_KEY" "$usdc" "faucet(address,uint256)" "$TENANT" "$amount"
    cast send -q --rpc-url "$RPC" --private-key "$TENANT_KEY" "$usdc" "transfer(address,uint256)" "$company" "$amount"
    wait_for 60 "the credits to show in the tenant balance" has_balance
}
has_balance() { api GET /api/payment/balance 2>/dev/null | jq -e '.balance >= 25' >/dev/null; }

node_id() {
    curl -fsS "$ORCH_URL/api/nodes/search" | jq -er --arg n "$1" '.data[] | select(.operatorName == $n) | .nodeId'
}
# vm_is <id> <status number> (3 Running, 9 Deleted, see VmStatus); stops at Error (11).
vm_is() {
    local st; st="$(api GET "/api/vms/$1" | jq -r '.vm.status')" || return 1
    [ "$st" != 11 ] || die "VM $1 went to Error"
    [ "$st" = "$2" ]
}
vm_has_address() { [ "$(api GET "/api/vms/$1" | jq -r '.vm.networkConfig.isIpAssigned')" = true ]; }
vm_node() { api GET "/api/vms/$1" | jq -r '.vm.nodeId'; }
node_status() { api GET "/api/nodes/$1" | jq -r '.status'; } # 0 Offline, 1 Online
node_offline() { [ "$(node_status "$1")" = 0 ]; }
pushed_commands() { docker exec "$NODE_B" grep -c 'Received pushed command' /var/log/decloud/agent.log || true; }
pushed_more_than() { [ "$(pushed_commands)" -gt "$1" ]; }
no_handshake() { ! handshake "$1" "$2"; }
unreachable() { ! agent_answers "$1"; }
# The id of node A's relay VM, which is also its name in libvirt.
relay_vm() {
    docker exec "$NODE_A" curl -fsS -m 5 http://127.0.0.1:5100/api/vms 2>/dev/null \
        | jq -er '[.[] | select(.spec.role == "Relay") | .vmId][0]'
}
relay_replaced() { local now; now="$(relay_vm)" && [ "$now" != "$1" ]; }
# From outside (the NAT box's side of the lab internet) to node A's public address.
from_internet() { docker exec "$NAT" timeout 8 bash -c "exec 3<>/dev/tcp/198.51.100.21/$1 && $2" 2>/dev/null; }
# The SSH server of the tenant VM greets on its custom port.
custom_port_answers() { [ "$(from_internet "$1" 'head -c 4 <&3')" = SSH- ]; }

# The public address of the relay that node B's tunnel goes to.
relay_of_b() { docker exec "$NODE_B" wg show wg-relay endpoints 2>/dev/null | awk '{print $2}' | cut -d: -f1; }
b_uses() { [ "$(relay_of_b)" = "$1" ] && handshake "$NODE_B" wg-relay; }
orchestrator_reaches_b() { local ip; ip="$(tunnel_ip_b)"; [ -n "$ip" ] && agent_answers "$ip"; }

# --- Check 9: what the orchestrator's database holds about a VM's copies.
manifest() { # manifest <vm id> <mongosh expression on m>
    docker exec "$MONGO" mongosh --quiet decloud_dev --eval \
        "const m = db.blockstore_manifests.findOne({VmId: '$1'}); if (m) print($2)"
}
manifest_exists() { [ -n "$(manifest "$1" m.Version)" ]; }
by_the_stores() { [ "$(manifest "$1" m.ConfirmedByStores)" = true ]; }
confirmed_from() { local v; v="$(manifest "$1" m.ConfirmedVersion)"; [ "${v:-0}" -ge "$2" ]; }
# Run a command as root inside a VM, through its guest agent, and print its output.
in_vm() { # in_vm <node container> <vm id> <shell command>
    local pid out
    pid="$(docker exec "$1" virsh qemu-agent-command "$2" "$(jq -cn --arg c "$3" \
        '{execute:"guest-exec",arguments:{path:"/bin/sh",arg:["-c",$c],"capture-output":true}}')" 2>/dev/null \
        | jq -er '.return.pid')" || return 1
    for _ in $(seq 150); do
        out="$(docker exec "$1" virsh qemu-agent-command "$2" \
            "{\"execute\":\"guest-exec-status\",\"arguments\":{\"pid\":$pid}}" 2>/dev/null)" || return 1
        if jq -e '.return.exited' <<<"$out" >/dev/null; then
            jq -r '.return["out-data"] // ""' <<<"$out" | base64 -d
            jq -e '.return.exitcode == 0' <<<"$out" >/dev/null
            return
        fi
        sleep 2
    done
    return 1
}
vm_answers() { in_vm "$1" "$2" true; }
vm_settled() { in_vm "$1" "$2" 'cloud-init status --wait >/dev/null; test -f /var/lib/cloud/instance/boot-finished'; }
moved_from() { [ "$(vm_node "$1")" != "$2" ] && vm_is "$1" 3; }
# The hashes of all program files and of a random file, kept in the VM itself.
# Updates are turned off, so that nothing but the rebuild can change them.
NOTE_FILES='systemctl mask --now unattended-upgrades apt-daily.timer apt-daily-upgrade.timer >/dev/null 2>&1
    head -c 100000000 /dev/urandom >/root/lab.bin
    find /usr /boot /opt /root/lab.bin -xdev -type f -print0 | xargs -0 sha256sum >/root/lab.sums
    sync; wc -l </root/lab.sums; sha256sum /root/lab.sums'
SAME_FILES='sha256sum --check --quiet /root/lab.sums && wc -l </root/lab.sums && sha256sum /root/lab.sums'
blockstore_vm() {
    docker exec "$1" curl -fsS -m 5 http://127.0.0.1:5100/api/vms \
        | jq -er '[.[] | select(.spec.role == "BlockStore") | .spec.ipAddress][0]'
}

# --- Migration: a VM of node B moves to node A, by the calls of the website.
move_step() { api GET "/api/vms/$1" | jq -r '.vm.move.step // "none"'; }
move_at() { [[ "$(move_step "$1")" == $2 ]]; } # move_at <vm id> <pattern of steps>
migrate() { # migrate <vm id> <node id> <when I say so: true|false>
    api POST "/api/vms/$1/migration" "$(jq -n --arg n "$2" --argjson w "$3" \
        '{constraints:[], nodeId:$n, whenISaySo:$w}')" >/dev/null || die "the migration of VM $1 didn't start"
}
runs_on() { [ "$(vm_node "$1")" = "$2" ] && vm_is "$1" 3 && move_at "$1" none; }
port_of() { api GET "/api/vms/$1/direct-access" | jq -er '.portMappings[] | select(.vmPort == 22) | .publicPort'; }
port_answers() { local port; port="$(port_of "$1")" && custom_port_answers "$port"; }

check_migration() {
    local a_id b_id vm files boot
    a_id="$(node_id lab-node-a)"; b_id="$(node_id lab-node-b)"
    say "Migration: a VM without copies on node B, behind the NAT box"
    new_tenant
    vm="$(api POST /api/vms "$(jq -n --arg n "$b_id" '{name:"lab-moving-vm", nodeId:$n,
        spec:{virtualCpuCores:1, memoryBytes:1073741824, diskBytes:10737418240, replicationFactor:0}}')" | jq -r .vmId)"
    [ -n "$vm" ] && [ "$vm" != null ] || die "the VM was not created"
    wait_for 1500 "VM $vm to run" vm_is "$vm" 3
    wait_for 900 "VM $vm to finish its first boot" vm_settled "$NODE_B" "$vm"
    files="$(in_vm "$NODE_B" "$vm" "$NOTE_FILES")" || die "noting the files of VM $vm failed"
    [ "$(head -n 1 <<<"$files")" -gt 1000 ] || die "too few files to compare in VM $vm: $files"
    boot="$(in_vm "$NODE_B" "$vm" 'cat /proc/sys/kernel/random/boot_id')"
    wait_for 300 "the orchestrator to know the VM's address" vm_has_address "$vm"
    api POST "/api/vms/$vm/direct-access/ports" '{"vmPort":22,"label":"ssh"}' >/dev/null || die "no custom port was opened"
    wait_for 600 "the VM's SSH server on its custom port" port_answers "$vm"

    say "Migration: cancelled once the copy is there; the VM never stopped"
    sign_in; migrate "$vm" "$a_id" true
    wait_for 2400 "node A to have a copy" move_at "$vm" Ready
    api DELETE "/api/vms/$vm/migration" >/dev/null || die "the migration was not cancelled"
    runs_on "$vm" "$b_id" || die "after the cancelled migration, VM $vm is not simply running on node B"
    [ "$(in_vm "$NODE_B" "$vm" 'cat /proc/sys/kernel/random/boot_id')" = "$boot" ] || die "the cancelled migration restarted VM $vm"

    # Written when the copy is already there, so only the last copy can hold it.
    say "Migration: to node A, with a change made after the copy"
    sign_in; migrate "$vm" "$a_id" true
    wait_for 2400 "node A to have a copy again" move_at "$vm" Ready
    in_vm "$NODE_B" "$vm" 'echo late >/root/late' || die "writing into VM $vm failed"
    api POST "/api/vms/$vm/migration/switch" >/dev/null || die "the switch-over was refused"
    wait_for 2400 "VM $vm to run on node A" runs_on "$vm" "$a_id"
    say "$(api GET "/api/vms/$vm" | jq -r '.vm.statusMessage')"
    wait_for 600 "the VM to boot on node A" vm_answers "$NODE_A" "$vm"
    [ "$(in_vm "$NODE_A" "$vm" "$SAME_FILES")" = "$files" ] || die "files of VM $vm changed in the migration"
    [ "$(in_vm "$NODE_A" "$vm" 'cat /root/late')" = late ] || die "VM $vm lost the change made before it was shut down"
    wait_for 600 "the custom port to answer on node A" port_answers "$vm"
    wait_for 600 "node B to delete its own" vm_gone_from "$NODE_B" "$vm"

    say "Migration: back to node B, which is lost while the VM is off"
    sign_in; migrate "$vm" "$b_id" false
    wait_for 2400 "the VM to be shut down for the last copy" move_at "$vm" "@(LastCopy|Starting)"
    docker kill "$NODE_B" >/dev/null
    wait_for 1500 "VM $vm to run on node A again" runs_on "$vm" "$a_id"
    wait_for 600 "the VM to boot again" vm_answers "$NODE_A" "$vm"
    [ "$(in_vm "$NODE_A" "$vm" "$SAME_FILES")" = "$files" ] || die "files of VM $vm changed in the failed migration"

    say "GO: a VM without copies was migrated from behind CGNAT to a public node; $(head -n 1 <<<"$files") files and its last change were the same, its custom port was opened again; a cancelled migration left it running, and one whose new node was lost brought it back"
}
vm_gone_from() { ! docker exec "$1" virsh list --all --name | grep -q "$2"; }

cmd_logs() {
    for c in "$NODE_A" "$NODE_B" "$NODE_C"; do
        echo "=================== $c"
        docker exec "$c" tail -n 300 /var/log/decloud/agent.log || true
        docker exec "$c" virsh list --all || true
        docker exec "$c" sh -c 'wg show 2>&1; ip -4 -br addr; ip route' || true
        for vm in $(docker exec "$c" virsh list --all --name 2>/dev/null); do
            echo "--- console log of $vm"
            docker exec "$c" sh -c "tail -n 60 /var/log/libvirt/qemu/$vm.log" || true
        done
    done
    echo "=================== orchestrator WireGuard"
    docker exec "$ORCH" sh -c 'wg show 2>&1; ip route' || true
    echo "=================== NAT box"
    docker exec "$NAT" sh -c 'iptables -t nat -L -n -v; iptables -L FORWARD -n -v' || true
}

cmd_down() {
    docker rm -f "$NODE_A" "$NODE_B" "$NODE_C" "$NAT" >/dev/null 2>&1 || true
    if [ -f "$RUN_DIR/stack.env" ]; then
        # The lab orchestrator holds the lab network; dev/decloud-dev up makes a plain one again.
        lab_compose rm -sf orchestrator >/dev/null 2>&1 || true
    fi
    docker network rm "$NET_CARRIER" "$NET_INTERNET" >/dev/null 2>&1 || true
    rm -f "$LAB_ENV"
    say "Lab removed (the dev stack itself: dev/decloud-dev down)"
}

cmd_up() {
    [ -e /dev/kvm ] || die "no /dev/kvm on this machine: the lab nodes run real VMs"
    [ -f "$RUN_DIR/stack.env" ] || die "no stack (run: dev/decloud-dev up)"
    cmd_down >/dev/null

    say "Building the lab node image (real NodeAgent from $(git -C "$ROOT/DeCloud.NodeAgent" rev-parse --short HEAD))"
    docker build -q -f "$HERE/node.Dockerfile" \
        --build-context shared="$ROOT/Decloud.Shared" \
        --build-context lab="$HERE" \
        -t "$IMAGE" "$ROOT/DeCloud.NodeAgent" >/dev/null

    say "Networks: lab internet 198.51.100.0/24, carrier 100.64.1.0/24 (no way out but the NAT box)"
    docker network create --subnet 198.51.100.0/24 "$NET_INTERNET" >/dev/null
    docker network create --internal --subnet 100.64.1.0/24 "$NET_CARRIER" >/dev/null

    say "The simulated nodes stop (the lab is about real ones)"
    docker compose -f "$DEV/compose.yml" --env-file "$RUN_DIR/stack.env" stop node-1 node-2 >/dev/null

    say "Orchestrator on the lab internet at 198.51.100.10, with its WireGuard tunnel"
    lab_compose up -d --build --wait --no-deps orchestrator
    docker exec "$ORCH" /lab/orchestrator-wg.sh

    say "NAT box at $NAT_PUBLIC_IP, in front of the carrier network"
    docker run -d --name "$NAT" --hostname nat-box --cap-add NET_ADMIN \
        --sysctl net.ipv4.ip_forward=1 \
        --network "$NET_INTERNET" --ip "$NAT_PUBLIC_IP" \
        --entrypoint /bin/sleep "$IMAGE" infinity >/dev/null
    docker network connect --ip "$NAT_CARRIER_IP" "$NET_CARRIER" "$NAT"
    docker exec "$NAT" sh -c '
        set -e
        out=$(ip -4 -o addr show | awk "/198\.51\.100\.30/ {print \$2}")
        iptables -t nat -A POSTROUTING -s 100.64.1.0/24 -o "$out" -j MASQUERADE
        iptables -P FORWARD DROP
        iptables -A FORWARD -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT
        iptables -A FORWARD -s 100.64.1.0/24 -o "$out" -j ACCEPT'

    say "Node A at 198.51.100.21 (public)"
    start_node "$NODE_A" lab-node-a "$NET_INTERNET" 198.51.100.21 198.51.100.21
    say "Node B at 100.64.1.21, behind the NAT box"
    start_node "$NODE_B" lab-node-b "$NET_CARRIER" 100.64.1.21 "$NAT_PUBLIC_IP"
    docker exec "$NODE_B" ip route replace default via "$NAT_CARRIER_IP"

    say "Starting both agents"
    start_agent "$NODE_A" lab-node-a
    start_agent "$NODE_B" lab-node-b

    say "Check 1: node A runs the relay and becomes ready"
    wait_for 3000 "lab-node-a to become ready (relay, DHT and BlockStore VMs)" ready lab-node-a
    wait_for 600 "the relay to take in node A's own system VMs" \
        docker exec "$NODE_A" grep -q 'WG mesh enrollment proxied successfully' /var/log/decloud/agent.log

    say "Check 2: node B, behind the NAT box, gets a relay and tunnels to it"
    wait_for 900 "node B's wg-relay tunnel to handshake with node A" handshake "$NODE_B" wg-relay
    say "Check 3: the orchestrator reaches node B's agent through the tunnel"
    wait_for 300 "the orchestrator's tunnel to handshake with the relay" handshake "$ORCH" wg-relay-client
    local tip; tip="$(tunnel_ip_b)"
    [ -n "$tip" ] || die "node B has no wg-relay address"
    wait_for 120 "the orchestrator to reach node B at $tip:5443" agent_answers "$tip"
    say "Check 4: there is no way to node B around the tunnel"
    if agent_answers 100.64.1.21; then die "the orchestrator reached node B's carrier address directly"; fi
    say "Node B becomes ready (its system VMs, over the tunnel)"
    wait_for 3000 "lab-node-b to become ready" ready lab-node-b
    if [ "${1:-}" = migration ]; then check_migration; return; fi

    say "Check 5: a tenant VM runs on node B, created through the tunnel"
    new_tenant
    local b_id a_id vm before
    b_id="$(node_id lab-node-b)"; a_id="$(node_id lab-node-a)"
    before="$(pushed_commands)"
    vm="$(api POST /api/vms "$(jq -n --arg n "$b_id" '{name:"lab-tenant-vm", nodeId:$n,
        spec:{virtualCpuCores:1, memoryBytes:1073741824, diskBytes:10737418240, replicationFactor:0}}')" | jq -r .vmId)"
    [ -n "$vm" ] && [ "$vm" != null ] || die "the tenant VM was not created"
    wait_for 1500 "tenant VM $vm to run" vm_is "$vm" 3
    [ "$(vm_node "$vm")" = "$b_id" ] || die "tenant VM $vm runs on $(vm_node "$vm"), not node B"
    pushed_more_than "$before" || die "node B got no command pushed through the tunnel"
    docker exec "$NODE_B" virsh domstate "$vm" | grep -q running || die "node B's libvirt does not run VM $vm"

    say "Check 5: a custom port of that VM answers on node A's public address"
    local port
    wait_for 300 "the orchestrator to know the tenant VM's address" vm_has_address "$vm"
    port="$(api POST "/api/vms/$vm/direct-access/ports" '{"vmPort":22,"label":"ssh"}' | jq -er .publicPort)" \
        || die "no custom port was opened"
    wait_for 600 "the tenant VM's SSH server on 198.51.100.21:$port" custom_port_answers "$port"
    if from_internet 8080 true; then die "the relay's API (port 8080) is open to the internet"; fi

    say "Check 6: losing the relay (node A cut off from the lab internet)"
    docker network disconnect "$NET_INTERNET" "$NODE_A"
    wait_for 600 "node B's tunnel to lose its relay" no_handshake "$NODE_B" wg-relay
    wait_for 60 "the orchestrator to lose node B's tunnel address" unreachable "$tip"
    wait_for 900 "the orchestrator to see node A offline" node_offline "$a_id"
    # Node B itself still reaches the orchestrator through the NAT box, so it
    # stays online, and its VM stays where it is.
    [ "$(node_status "$b_id")" = 1 ] || die "node B is not online during the relay outage"
    vm_is "$vm" 3 || die "the tenant VM is not running during the relay outage"
    [ "$(vm_node "$vm")" = "$b_id" ] || die "the tenant VM was moved during the relay outage"

    say "Check 6: the relay comes back by itself"
    docker network connect --ip 198.51.100.21 "$NET_INTERNET" "$NODE_A"
    wait_for 900 "node B's tunnel to handshake again" handshake "$NODE_B" wg-relay
    wait_for 300 "the orchestrator to reach node B at $tip again" agent_answers "$tip"
    wait_for 120 "the custom port to answer again" custom_port_answers "$port"

    # A new relay VM: another address, and nothing known of the old one. Port
    # 5443 is the way of web addresses and custom domains (Caddy goes there).
    say "Check 7: the relay VM is replaced"
    local old_relay; old_relay="$(relay_vm)" || die "node A reports no relay VM"
    docker exec "$NODE_A" virsh destroy "$old_relay" >/dev/null
    wait_for 1800 "a new relay VM on node A" relay_replaced "$old_relay"
    wait_for 600 "the orchestrator to reach node B at $tip through the new relay" agent_answers "$tip"
    wait_for 120 "the custom port to answer through the new relay" custom_port_answers "$port"
    if from_internet 8080 true; then die "the new relay's API (port 8080) is open to the internet"; fi

    before="$(pushed_commands)"
    api DELETE "/api/vms/$vm" >/dev/null || die "deleting the tenant VM failed"
    wait_for 600 "tenant VM $vm to be deleted" vm_is "$vm" 9
    pushed_more_than "$before" || die "after the outage, node B got no command pushed through the tunnel"

    # Node A freezes as a whole: nothing answers any more and nothing refuses a
    # connection either, as when a server loses its power.
    say "Check 8: node C at 198.51.100.22 (public), a second relay"
    start_node "$NODE_C" lab-node-c "$NET_INTERNET" 198.51.100.22 198.51.100.22
    start_agent "$NODE_C" lab-node-c
    wait_for 3000 "lab-node-c to become ready" ready lab-node-c
    b_uses 198.51.100.21 || die "node B is not on node A's relay"

    say "Check 8: node A's relay goes silent; node B moves to node C's"
    docker pause "$NODE_A" >/dev/null
    wait_for 900 "node B's tunnel to go to node C" b_uses 198.51.100.22
    wait_for 300 "the orchestrator to reach node B through node C" orchestrator_reaches_b
    wait_for 900 "lab-node-b to be ready again" ready lab-node-b

    say "Check 8: node A comes back; node B stays where it is"
    docker unpause "$NODE_A" >/dev/null
    wait_for 900 "lab-node-a to be ready again" ready lab-node-a
    sleep 120 # eight heartbeats of node B: time enough to move it back by mistake
    b_uses 198.51.100.22 || die "node B left node C's relay when node A came back"
    orchestrator_reaches_b || die "the orchestrator lost node B when node A came back"

    # The purpose of the BlockStore: a node dies for good, and its VM comes back
    # on another node from the blocks that node's store already holds.
    say "Check 9: a VM on node B with one copy"
    new_tenant # a fresh sign-in: the first one ends after an hour
    vm="$(api POST /api/vms "$(jq -n --arg n "$b_id" '{name:"lab-copied-vm", nodeId:$n,
        spec:{virtualCpuCores:1, memoryBytes:1073741824, diskBytes:10737418240, replicationFactor:1}}')" | jq -r .vmId)"
    [ -n "$vm" ] && [ "$vm" != null ] || die "the VM with a copy was not created"
    wait_for 1500 "VM $vm to run" vm_is "$vm" 3
    wait_for 900 "VM $vm to finish its first boot" vm_settled "$NODE_B" "$vm"
    local files; files="$(in_vm "$NODE_B" "$vm" "$NOTE_FILES")" || die "noting the files of VM $vm failed"
    [ "$(head -n 1 <<<"$files")" -gt 1000 ] || die "too few files to compare in VM $vm: $files"

    # A round under way may have read the disk before the file was written, so
    # only the second new version surely holds it.
    wait_for 1200 "the first version of the copy" manifest_exists "$vm"
    local version; version="$(( $(manifest "$vm" m.Version) + 2 ))"
    wait_for 3600 "a full copy of version $version or later" confirmed_from "$vm" "$version"
    # Counted and signed by the block store on the VM's node, not by the orchestrator's own count.
    wait_for 900 "that copy being confirmed by the node's own block store" by_the_stores "$vm"

    say "Check 9: node B is lost for good; the VM is rebuilt on another node"
    docker kill "$NODE_B" >/dev/null
    wait_for 900 "the orchestrator to see node B offline" node_offline "$b_id"
    local blocks; blocks="$(manifest "$vm" 'm.ConfirmedChunkMap.map(c => c[1]).join("\n")' | sort -u)"
    wait_for 1800 "VM $vm to run on another node" moved_from "$vm" "$b_id"
    local new="$NODE_A"
    [ "$(vm_node "$vm")" = "$a_id" ] || new="$NODE_C"
    wait_for 600 "the rebuilt VM to boot" vm_answers "$new" "$vm"

    say "Check 9: every block and every file is the same"
    docker exec -i "$new" python3 -c "$(cat "$HERE/check-blocks.py")" "$(blockstore_vm "$new")" <<<"$blocks" \
        || die "blocks of VM $vm are missing or different"
    local after; after="$(in_vm "$new" "$vm" "$SAME_FILES")" || true
    [ "$after" = "$files" ] || die "files of VM $vm changed in the rebuild: $after"
    say "$(head -n 1 <<<"$files") files are the same"

    say "GO: relay on node A; node B behind CGNAT reachable only through it (tunnel IP $tip); a tenant VM ran there; the tunnel and its custom port survived losing and replacing the relay; when the relay went silent, node B moved to another; a VM of a lost node was rebuilt from its copy, unchanged"
}

case "${1:-up}" in
    up) cmd_up ;;
    migration) cmd_up migration ;;
    logs) cmd_logs ;;
    down) cmd_down ;;
    *) die "usage: dev/lab/lab.sh [up|migration|logs|down]" ;;
esac
