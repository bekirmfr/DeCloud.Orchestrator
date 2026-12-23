#!/usr/bin/env bash
# =============================================================================
# Lab spike (TEST ONLY): can a real node run in a container?
#
# Adds one real node (the real NodeAgent, real libvirt, real KVM VMs) to the
# running local stack and waits until its DHT system VM is running and the
# orchestrator lists the node as ready. Answers the go/no-go question for the
# network lab (orchestrator + public relay node + node behind CGNAT).
#
#   dev/decloud-dev up        first, the usual stack
#   dev/lab/spike.sh          then this; needs /dev/kvm
#   dev/lab/spike.sh down     remove the lab node
#
# Like the stack, every run starts from nothing: a fresh operator key (kept in
# dev/.run/lab.env, mode 600), a fresh machine id and SSH CA. Nothing reads
# your own settings, and the node talks only to the local orchestrator.
# =============================================================================
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEV="$(cd "$HERE/.." && pwd)"
ROOT="$(cd "$DEV/../.." && pwd)"
RUN_DIR="$DEV/.run"
LAB_ENV="$RUN_DIR/lab.env"
ORCH_URL="http://127.0.0.1:5050"
NODE=decloud-lab-node
NODE_NAME=lab-node-1
NODE_IP=10.20.250.21
NETWORK=decloud-dev_devnet
IMAGE=decloud-labnode:dev

say() { printf '\033[1m==> %s\033[0m\n' "$*"; }
die() { printf 'lab spike: %s\n' "$*" >&2; exit 1; }
on_node() { docker exec "$NODE" "$@"; }
write_on_node() { docker exec -i "$NODE" sh -c "umask 077; cat >$1"; }
cast() { docker run --rm --entrypoint cast decloud-devchain:dev "$@"; }

wait_for() {
    local limit="$1" what="$2"; shift 2
    local start=$SECONDS
    until "$@"; do
        (( SECONDS - start < limit )) || die "timed out after ${limit}s waiting for $what (see: dev/lab/spike.sh logs)"
        sleep 5
    done
}

node_entry() { curl -fsS "$ORCH_URL/api/nodes/search" 2>/dev/null | sed 's/},{/},\n{/g' | grep "\"operatorName\":\"$NODE_NAME\""; }
registered() { node_entry >/dev/null; }
ready() { node_entry | grep -q '"schedulingReady":true'; }
systemd_up() { on_node systemctl is-active --quiet libvirtd 2>/dev/null; }

cmd_logs() {
    on_node systemctl --no-pager status libvirtd decloud-node-agent || true
    on_node journalctl --no-pager -u 'libvirtd*' -u 'virtlogd*' -n 80 || true
    on_node tail -n 400 /var/log/decloud/agent.log || true
    on_node virsh list --all || true
    on_node virsh net-list --all || true
    for vm in $(on_node virsh list --all --name 2>/dev/null); do
        echo "--- console log of $vm"
        on_node sh -c "tail -n 80 /var/log/libvirt/qemu/$vm.log" || true
    done
    node_entry || echo "node not listed by the orchestrator"
}

cmd_down() {
    docker rm -f "$NODE" >/dev/null 2>&1 || true
    rm -f "$LAB_ENV"
    say "Lab node removed"
}

cmd_up() {
    [ -e /dev/kvm ] || die "no /dev/kvm on this machine: the lab node runs real VMs"
    [ -f "$RUN_DIR/stack.env" ] || die "no stack (run: dev/decloud-dev up)"
    curl -fsS "$ORCH_URL/health" >/dev/null || die "orchestrator not reachable at $ORCH_URL"
    cmd_down >/dev/null

    say "Building the lab node image (real NodeAgent from $(git -C "$ROOT/DeCloud.NodeAgent" rev-parse --short HEAD))"
    docker build -q -f "$HERE/node.Dockerfile" \
        --build-context shared="$ROOT/Decloud.Shared" \
        --build-context lab="$HERE" \
        -t "$IMAGE" "$ROOT/DeCloud.NodeAgent" >/dev/null

    # A throwaway operator key, like the simulated nodes' (decloud-dev up).
    (umask 077; echo "LAB_NODE_PRIVATE_KEY=0x$(openssl rand -hex 32)" > "$LAB_ENV")
    local key wallet
    key="$(. "$LAB_ENV"; echo "$LAB_NODE_PRIVATE_KEY")"
    wallet="$(cast wallet address --private-key "$key")"

    say "Starting the lab node at $NODE_IP (privileged, /dev/kvm, systemd)"
    # Privileged: libvirt needs to create bridges, iptables rules and cgroups
    # for its VMs. Only for this test container, on a disposable machine.
    docker run -d --name "$NODE" --hostname "$NODE_NAME" \
        --privileged --device /dev/kvm \
        --tmpfs /run --tmpfs /run/lock \
        --network "$NETWORK" --ip "$NODE_IP" \
        "$IMAGE" >/dev/null
    wait_for 120 "systemd and libvirtd in the lab node" systemd_up
    on_node virsh net-autostart default >/dev/null
    on_node virsh net-start default >/dev/null 2>&1 || true

    say "Creating the node's identity (what install.sh and 'decloud register' do)"
    on_node sh -c 'tr -d - </proc/sys/kernel/random/uuid >/etc/machine-id'
    on_node ssh-keygen -q -t ed25519 -f /etc/ssh/decloud_ca -N "" -C "DeCloud SSH CA"
    write_on_node /etc/decloud/settings.json <<EOF
{
  "version": 1,
  "orchestrator_url": "http://10.20.250.10:5000",
  "wallet": "$wallet",
  "name": "$NODE_NAME",
  "country": "ZZ",
  "region": "default",
  "zone": "default",
  "public_ip": "$NODE_IP"
}
EOF

    # The signed node declaration, the same message 'decloud register' signs
    # (see DeCloud.NodeAgent/tests/DeCloud.NodeAgent.SimHost/OperatorDeclaration.cs).
    local tos tos_version tos_hash machine_id ts message signature
    tos="$(curl -fsS "$ORCH_URL/api/tos")"
    tos_version="$(jq -r '(.data // .).version' <<<"$tos")"
    tos_hash="$(jq -r '(.data // .).hash' <<<"$tos")"
    machine_id="$(on_node cat /etc/machine-id)"
    ts="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    message="DeCloud Node Declaration

Country:    ZZ
Region:     default
Machine ID: $machine_id
Wallet:     $wallet
Terms of Service version: $tos_version
Terms of Service hash: $tos_hash
Timestamp:  $ts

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
        | write_on_node /etc/decloud/pending-auth

    say "Starting the node agent"
    on_node systemctl start decloud-node-agent
    wait_for 300 "the lab node to register" registered

    say "Evaluating the node (what 'decloud evaluate' does, on the node itself)"
    on_node curl -fsS -X POST -H 'Content-Type: application/json' -d '{}' \
        http://127.0.0.1:5100/api/orchestrator/evaluate >/dev/null \
        || die "evaluate failed"

    # Ready means every system VM the node owes (DHT, and BlockStore on a
    # big disk) is running in real KVM and its services answer. On a GitHub
    # runner each system VM takes about 14 minutes, one after the other.
    say "Waiting for the system VMs to boot in real KVM and the node to become ready"
    wait_for 2700 "the lab node to become scheduling-ready" ready

    on_node virsh list
    say "GO: a real node in a container ran its system VMs and became ready"
}

case "${1:-up}" in
    up) cmd_up ;;
    logs) cmd_logs ;;
    down) cmd_down ;;
    *) die "usage: dev/lab/spike.sh [up|logs|down]" ;;
esac
