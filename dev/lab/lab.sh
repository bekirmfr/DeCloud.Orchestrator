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
#
#   dev/decloud-dev up        first, the usual stack
#   dev/lab/lab.sh            then this; needs /dev/kvm and WireGuard in the kernel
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
ORCH=decloud-dev-orchestrator-1

say() { printf '\033[1m==> %s\033[0m\n' "$*"; }
die() { printf 'lab: %s\n' "$*" >&2; exit 1; }
cast() { docker run --rm --entrypoint cast decloud-devchain:dev "$@"; }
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

cmd_logs() {
    for c in "$NODE_A" "$NODE_B"; do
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
    docker rm -f "$NODE_A" "$NODE_B" "$NAT" >/dev/null 2>&1 || true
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

    say "GO: relay on node A, node B behind CGNAT reachable only through it (tunnel IP $tip)"
}

case "${1:-up}" in
    up) cmd_up ;;
    logs) cmd_logs ;;
    down) cmd_down ;;
    *) die "usage: dev/lab/lab.sh [up|logs|down]" ;;
esac
