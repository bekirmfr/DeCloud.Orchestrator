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
#   node C        198.51.100.22  public, a second relay; only for the network recipe
#
#   dev/decloud-dev up        first, the usual stack
#   dev/lab/lab.sh up <recipe>   then this: isolation, network, lost-node,
#                             migration, export, snapshots, system-vm-update,
#                             security, ssh-keys, lines, upgrade, busy-disk or busy-line;
#                             needs /dev/kvm and WireGuard in the kernel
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
SPEED_SERVER=decloud-lab-speed # only for the busy-line recipe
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
    docker exec "$c" bash -c 'DECLOUD_INSTALL_SOURCE_ONLY=1 . /usr/local/share/decloud/install.sh
        ensure_address_filter' >/dev/null || die "the installer's address filter step failed in $name"
    [ -z "${STORE_PROGRAM:-}" ] || {
        docker exec "$c" mkdir -p -m 700 /var/lib/decloud/vms/artifact-cache
        docker cp -q "$STORE_PROGRAM" "$c:/var/lib/decloud/vms/artifact-cache/$(basename "$STORE_PROGRAM")"
    }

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

# The node's own tools reach its program through a socket only root can open; an
# address, 127.0.0.1 included, is trusted for nothing.
on_node() { local node="$1"; shift; docker exec "$node" curl --unix-socket /run/decloud/agent.sock "$@"; }

start_agent() {
    docker exec "$1" systemctl start decloud-node-agent
    wait_for 300 "$2 to register" registered "$2"
    # What 'decloud evaluate' does, on the node itself.
    on_node "$1" -fsS -X POST -H 'Content-Type: application/json' -d '{}' \
        http://localhost/api/orchestrator/evaluate >/dev/null \
        || die "evaluate failed on $2"
}

# The checks read what the nodes and the orchestrator report.
# WireGuard peer with a handshake in the last 3 minutes.
handshake() { docker exec "$1" wg show "$2" latest-handshakes 2>/dev/null | awk -v now="$(date +%s)" '$2 > 0 && now - $2 < 180 {ok=1} END {exit !ok}'; }
tunnel_ip_b() { docker exec "$NODE_B" ip -4 -o addr show wg-relay 2>/dev/null | awk '{print $4}' | cut -d/ -f1; }
# A TCP connection to node B's agent HTTPS port (5443) within 5 seconds.
agent_answers() { docker exec "$ORCH" timeout 5 bash -c "exec 3<>/dev/tcp/$1/5443" 2>/dev/null; }

# --- A tenant, as tests/DeCloud.Scenarios/Tenant.cs does it: Sign-In With
# Ethereum, ToS acceptance, credits bought with test USDC.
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
    on_node "$NODE_A" -fsS -m 5 http://localhost/api/vms 2>/dev/null \
        | jq -er '[.[] | select(.spec.role == "Relay") | .vmId][0]'
}
relay_replaced() { local now; now="$(relay_vm)" && [ "$now" != "$1" ]; }
# From outside (the NAT box's side of the lab internet) to node A's public address.
from_internet() { docker exec "$NAT" timeout 8 bash -c "exec 3<>/dev/tcp/198.51.100.21/$1 && $2" 2>/dev/null; }
no_rule() { ! docker exec "$1" iptables -C $2 2>/dev/null; } # no_rule <node container> <rule>
# The SSH server of the tenant VM greets on its custom port.
custom_port_answers() { [ "$(from_internet "$1" 'head -c 4 <&3')" = SSH- ]; }

# The public address of the relay that node B's tunnel goes to.
relay_of_b() { docker exec "$NODE_B" wg show wg-relay endpoints 2>/dev/null | awk '{print $2}' | cut -d: -f1; }
b_uses() { [ "$(relay_of_b)" = "$1" ] && handshake "$NODE_B" wg-relay; }
orchestrator_reaches_b() { local ip; ip="$(tunnel_ip_b)"; [ -n "$ip" ] && agent_answers "$ip"; }

# --- Lost node: what the orchestrator's database holds about a VM's copies.
manifest() { # manifest <vm id> <mongosh expression on m>
    docker exec "$MONGO" mongosh --quiet decloud_dev --eval \
        "const m = db.blockstore_manifests.findOne({VmId: '$1'}); if (m) print($2)"
}
relay_traffic_known() {
    [ "$(docker exec "$MONGO" mongosh --quiet decloud_dev --eval \
        "const t = db.nodes.findOne({_id: '$A_ID'}).RelayInfo.Traffic; print(t.BitsPerSecond > 0 && !!t.BusiestNodeId && t.Hours.length > 0)" 2>/dev/null)" = true ]
}
manifest_exists() { [ -n "$(manifest "$1" m.Version)" ]; }
by_the_stores() { [ "$(manifest "$1" m.ConfirmedByStores)" = true ]; }
confirmed_from() { local v; v="$(manifest "$1" m.ConfirmedVersion)"; [ "${v:-0}" -ge "$2" ]; }
# ask_guest <node container> <vm id> <command>: asks the guest agent of a VM, or of a machine
# that DeCloud knows nothing of (a path to its agent's socket instead of the id).
ask_guest() {
    if [[ "$2" == /* ]]; then
        docker exec "$1" python3 -c '
import socket, sys
s = socket.socket(socket.AF_UNIX); s.settimeout(20); s.connect(sys.argv[1])
s.sendall(sys.argv[2].encode() + b"\n"); print(s.makefile().readline())' "$2" "$3" 2>/dev/null
    else
        docker exec "$1" virsh qemu-agent-command "$2" "$3" 2>/dev/null
    fi
}
# Run a command as root inside a VM, through its guest agent, and print its output.
in_vm() { # in_vm <node container> <vm id> <shell command>
    local pid out
    pid="$(ask_guest "$1" "$2" "$(jq -cn --arg c "$3" \
        '{execute:"guest-exec",arguments:{path:"/bin/sh",arg:["-c",$c],"capture-output":true}}')" \
        | jq -er '.return.pid')" || return 1
    for _ in $(seq 150); do
        out="$(ask_guest "$1" "$2" "{\"execute\":\"guest-exec-status\",\"arguments\":{\"pid\":$pid}}")" || return 1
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
boot_id() { in_vm "$1" "$2" 'cat /proc/sys/kernel/random/boot_id'; }
booted_again() { local now; now="$(boot_id "$1" "$2")" && [ -n "$now" ] && [ "$now" != "$3" ]; }
# The node saw the VM boot again; the texts for "it can't tell" and "it didn't" are others.
restart_done() { api GET "/api/vms/$1" | jq -e '.vm | (.isRestarting | not) and any(.messages[]; .text == "The VM has restarted.")' >/dev/null; }
# While a round reads the frozen disk, the VM writes to this file instead.
copy_round_on() { docker exec "$1" sh -c "ls /var/lib/decloud/vms/$2/lazysync-overlay-*" >/dev/null 2>&1; }
# The port of a VM's screen on its node (virsh prints <address>:<port - 5900>).
screen_port() { local d; d="$(docker exec "$1" virsh vncdisplay "$2")" && echo $((5900 + ${d##*:})); }
screen_on() { # screen_on <node container> <address> <port>: does a VNC server answer there?
    [ "$(docker exec "$1" timeout 5 bash -c "exec 3<>/dev/tcp/$2/$3 && head -c 3 <&3" 2>/dev/null)" = RFB ]
}
vm_settled() { in_vm "$1" "$2" 'cloud-init status --wait >/dev/null; test -f /var/lib/cloud/instance/boot-finished'; }
moved_from() { [ "$(vm_node "$1")" != "$2" ] && vm_is "$1" 3; }
# The hashes of all program files and of a random file, kept in the VM itself.
# Updates are turned off, so that nothing but the rebuild can change them.
NOTE_FILES='systemctl mask --now unattended-upgrades apt-daily.timer apt-daily-upgrade.timer >/dev/null 2>&1
    head -c 100000000 /dev/urandom >/root/lab.bin
    find /usr /boot /opt /root/lab.bin -xdev -type f -print0 | xargs -0 sha256sum >/root/lab.sums
    sync; wc -l </root/lab.sums; sha256sum /root/lab.sums'
SAME_FILES='sha256sum --check --quiet /root/lab.sums && wc -l </root/lab.sums && sha256sum /root/lab.sums'
# The last number of the private addresses of a relay node's own DHT and store (RelaySubnetLayout in Shared).
DHT_OCTET=199 STORE_OCTET=202
reaches() { docker exec "$1" timeout 5 bash -c "exec 3<>/dev/tcp/$2" 2>/dev/null; } # reaches <container> <address>/<port>
# page_says <code> <container> <address>: what the status page there answers (the orchestrator has no curl)
page_says() {
    docker exec "$2" timeout 10 bash -c "exec 3<>/dev/tcp/$3/8080 && printf 'GET / HTTP/1.0\r\n\r\n' >&3 && head -n1 <&3" 2>/dev/null \
        | awk -v code="$1" '$2 == code {ok=1} END {exit !ok}'
}
blockstore_vm() {
    on_node "$1" -fsS -m 5 http://localhost/api/vms \
        | jq -er '[.[] | select(.spec.role == "BlockStore") | .spec.ipAddress][0]'
}

# --- The recipes. Each starts from a fresh, ready lab (cmd_up) and may leave it
# broken: a recipe is free to lose a node for good.
RECIPES=(isolation network lost-node migration export snapshots copy-encryption system-vm-update security ssh-keys lines upgrade busy-disk busy-line)

# customer_vm <name> <copies> [<node id>]: a VM on that node or node B, running; its id in VM.
customer_vm() {
    local on="${3:-$B_ID}"
    VM="$(api POST /api/vms "$(jq -n --arg n "$on" --arg name "$1" --argjson copies "$2" '{name:$name, nodeId:$n,
        spec:{virtualCpuCores:1, memoryBytes:1073741824, diskBytes:10737418240, replicationFactor:$copies}}')" | jq -r .vmId)"
    [ -n "$VM" ] && [ "$VM" != null ] || die "VM $1 was not created"
    wait_for 1500 "VM $VM to run" vm_is "$VM" 3
    [ "$(vm_node "$VM")" = "$on" ] || die "VM $VM runs on $(vm_node "$VM"), not node $on"
}
# apply_solution <design as JSON>: saves it and does it, as it is shown; its id in SOLUTION, the results in APPLIED.
apply_solution() {
    local solution check
    solution="$(api POST /api/solutions "$1" | jq .solution)"
    check="$(api POST /api/solutions/check "$solution")"
    jq -e .fits <<<"$check" >/dev/null || die "the solution doesn't fit: $check"
    SOLUTION="$(jq -r .id <<<"$solution")"
    APPLIED="$(api POST "/api/solutions/$SOLUTION/apply" "$(jq --argjson r "$(jq .revision <<<"$solution")" \
        '{revision:$r, nodes:(.parts | map({(.name):.nodeId}) | add), hourlyRate, templateFees}' <<<"$check")")" || die "the solution was not applied"
}
# vm_beside <vm id> <name> <copies>: a VM that has to stay on that VM's node, made
# as the Deploy page does it (a solution of the two); its id in VM.
vm_beside() {
    apply_solution "$(jq -n --arg id "$1" --arg name "$2" --argjson copies "$3" '{name:"Lab", rules:[{kind:"same-node", parts:["first", $name]}],
        parts:[{name:"first", vmId:$id}, {name:$name, new:{spec:{virtualCpuCores:1, memoryBytes:1073741824,
            diskBytes:10737418240, replicationFactor:$copies}}}]}')"
    VM="$(jq -r --arg name "$2" '.results[] | select(.name == $name) | .vmId // empty' <<<"$APPLIED")"
    [ -n "$VM" ] || die "VM $2 was not created: $APPLIED"
    wait_for 1500 "VM $VM to run" vm_is "$VM" 3
    [ "$(vm_node "$VM")" = "$(vm_node "$1")" ] || die "VM $VM doesn't run on the node of VM $1"
}
delete_vm() {
    api DELETE "/api/vms/$1" >/dev/null || die "deleting VM $1 failed"
    wait_for 600 "VM $1 to be deleted" vm_is "$1" 9
}

# times_cut_off <node container> <rounds>: how often a machine that gets its address on the
# node's bridge can't be reached afterwards, while the node changes its firewall all the time.
# The machine is a network namespace: it has the real filter of a customer's VM, but starts at once.
times_cut_off() {
    docker exec -i "$1" bash -s "$2" <<'EOF'
printf '#!/bin/sh\n[ "$1" != bound ] || ip addr add $ip/24 dev $interface\n' >/tmp/lab-dhcp && chmod +x /tmp/lab-dhcp
( while :; do iptables -t nat -N LAB_CHURN; iptables -t nat -A LAB_CHURN -p tcp --dport 1 -j RETURN
    iptables -t nat -F LAB_CHURN; iptables -t nat -X LAB_CHURN; done >/dev/null 2>&1 ) & churn=$!
cut=0
for i in $(seq "$1"); do
    mac="52:54:00:1a:b0:$(printf %02x "$i")"
    ip netns add lab-machine
    ip link add lab-port type veth peer name lab-nic address "$mac"
    ip link set lab-nic netns lab-machine; ip -n lab-machine link set lab-nic up
    ip link set lab-port master virbr0 up
    cat >/tmp/lab-binding.xml <<XML
<filterbinding><owner><name>lab-machine</name><uuid>$(cat /proc/sys/kernel/random/uuid)</uuid></owner>
<portdev name='lab-port'/><mac address='$mac'/><filterref filter='decloud-customer'>
<parameter name='CTRL_IP_LEARNING' value='dhcp'/><parameter name='DHCPSERVER' value='192.168.122.1'/></filterref></filterbinding>
XML
    # libvirt can also hit the clash here; then a real VM does not start.
    if virsh -q nwfilter-binding-create /tmp/lab-binding.xml >/dev/null 2>&1; then
        ip netns exec lab-machine udhcpc -i lab-nic -s /tmp/lab-dhcp -n -q -t 10 -T 1 >/dev/null 2>&1
        sleep 3
        address="$(ip -n lab-machine -4 -o addr show lab-nic | grep -o '192[0-9.]*' | head -n 1)"
        ip neigh flush dev virbr0
        [ -n "$address" ] && { echo >"/dev/udp/$address/9"; sleep 1; } 2>/dev/null
        ip neigh show dev virbr0 | grep -qi "lladdr $mac" || cut=$((cut + 1))
        virsh -q nwfilter-binding-delete lab-port >/dev/null 2>&1
    else
        cut=$((cut + 1))
    fi
    ip link del lab-port; ip netns del lab-machine
done
kill "$churn"; wait "$churn" 2>/dev/null
iptables -t nat -F LAB_CHURN 2>/dev/null; iptables -t nat -X LAB_CHURN 2>/dev/null
echo "$cut"
EOF
}

# --- One VM that wants the whole network line.
# A line of 60 Mbps in both directions on node A, and a server in the internet that sends and takes data without end.
SPEED_URL=http://198.51.100.60:8000
# What is too much waits up to 100 ms, as at a provider.
slow_line() {
    docker exec "$NODE_A" sh -ec 'dev="$(ip -4 -o addr show | awk "/198\.51\.100\./ {print \$2; exit}")"
        ip link add lab-in type ifb; ip link set lab-in up
        tc qdisc add dev "$dev" handle ffff: ingress
        tc filter add dev "$dev" parent ffff: protocol all prio 1 u32 match u32 0 0 action mirred egress redirect dev lab-in
        for d in "$dev" lab-in; do tc qdisc add dev "$d" root tbf rate 60mbit burst 256k latency 100ms; done'
}
# line_is <Mbps>: the same line gets faster or slower
line_is() {
    docker exec -e mbps="$1" "$NODE_A" sh -ec 'dev="$(ip -4 -o addr show | awk "/198\.51\.100\./ {print \$2; exit}")"
        for d in "$dev" lab-in; do tc qdisc change dev "$d" root tbf rate "${mbps}mbit" burst 256k latency 100ms; done'
}
start_speed_server() {
    docker run -d --rm --name "$SPEED_SERVER" --network decloud-lab-internet --ip 198.51.100.60 python:3-alpine python3 -c '
from http.server import *
class Speed(BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200); self.end_headers()
        while True: self.wfile.write(bytes(65536))
    def do_POST(self):
        while self.rfile.read(65536): pass
    def log_message(self, *_): pass
ThreadingHTTPServer(("", 8000), Speed).serve_forever()' >/dev/null
}
# gets, sends <vm id>: its speed in kbit/s over 12 seconds, on node A
# gets <vm> [<seconds>]: a minute for a part of a full line. The node tries for a few seconds now and then
# whether the line has more, and what is too much isn't shared: that counts, but only for as long as it takes.
gets() { in_vm "$NODE_A" "$1" "curl -s -m ${2:-12} -o /dev/null -w '%{speed_download}' $SPEED_URL || true" | awk '{print int($1 / 125)}'; }
sends() { in_vm "$NODE_A" "$1" "head -c 2000000000 /dev/zero | curl -s -m 12 -o /dev/null -H 'Expect:' -H 'Content-Length: 2000000000' -X POST -T - -w '%{speed_upload}' $SPEED_URL || true" | awk '{print int($1 / 125)}'; }
between() { [ "$2" -ge "$3" ] && [ "$2" -le "$4" ] || die "$1: $2 kbit/s, expected $3 to $4"; say "Busy line: $1: $2 kbit/s"; }
shaped_cards() { docker exec "$NODE_A" sh -c 'for d in /sys/class/net/virbr0/brif/*; do tc filter show dev "${d##*/}" egress 2>/dev/null; done' | grep -c 'device vms-in' || true; }
small_is_limited() { docker exec "$NODE_A" tc class show dev vms-in | grep -q 'ceil 10Mbit'; }
# What all VMs on node A together may get now, in kbit/s, and whether that is <from> to <to>
all_may_get() { docker exec "$NODE_A" tc class show dev vms-in | awk '$3 == "1:1" {for (i = 1; i < NF; i++) if ($i == "rate") r = $(i + 1)}
    END {n = r + 0; if (r ~ /Gbit/) n *= 1000000; else if (r ~ /Mbit/) n *= 1000; else if (r !~ /Kbit/) n /= 1000; print int(n)}'; }
# line_diary <seconds>: what went through, the ping and what the node allowed, to see why a speed is what it is
line_diary() {
    say "Busy line: the last $1 seconds, as down/up Mbps, ping in ms, at most down/up"
    docker exec "$NODE_A" sh -c "grep 'Line: ' /var/log/decloud/agent.log | tail -n $1" | sed 's/.*Line: //; s/ Mbps, ping / /; s/ ms, now at most / /; s/ Mbps$//' | paste -sd'|' | sed 's/|/ | /g'
}
all_may_get_between() { local now; now="$(all_may_get)"; [ "$now" -ge "$1" ] && [ "$now" -le "$2" ]; }
all_cards_shaped() { [ "$(shaped_cards)" = "$(docker exec "$NODE_A" sh -c 'ls /sys/class/net/virbr0/brif | wc -l')" ]; }

recipe_busy_line() {
    local small middle greedy line part alone beside without again
    say "Busy line: node A gets a line of 60 Mbps, and the orchestrator measures it"
    slow_line || die "node A's line could not be made slower"
    start_speed_server || die "no server to test the speed with"
    on_node "$NODE_A" -fsS -X POST -H 'Content-Type: application/json' -d '{}' http://localhost/api/orchestrator/evaluate >/dev/null || die "node A was not evaluated"
    # As if it had always had this line: what it learned before is from the lab's own, 200 times faster.
    docker exec "$NODE_A" sh -c 'systemctl stop decloud-node-agent; rm -f /var/lib/decloud/vms/line-speed.json
        mkdir -p /etc/systemd/system/decloud-node-agent.service.d
        printf "[Service]\nEnvironment=Logging__LogLevel__DeCloud=Debug\n" >/etc/systemd/system/decloud-node-agent.service.d/line.conf
        systemctl daemon-reload; systemctl start decloud-node-agent' || die "node A did not start again"
    wait_for 120 "node A's program to answer" on_node "$NODE_A" -fsS -o /dev/null http://localhost/api/node/snapshot
    new_tenant
    line="$(api GET "/api/nodes/$A_ID" | jq '.networkSpeed.downloadBitsPerSecond / 1000 | floor')"
    between "node A's line as measured" "$line" 25000 66000

    line_vm lab-small "$A_ID" '{"virtualCpuCores":1,"memoryBytes":1073741824,"diskBytes":10737418240,"replicationFactor":0,"bandwidthTier":0}'; small="$VM"
    line_vm lab-middle "$A_ID" '{"virtualCpuCores":1,"memoryBytes":1073741824,"diskBytes":10737418240,"replicationFactor":0,"bandwidthTier":1}'; middle="$VM"
    line_vm lab-greedy "$A_ID" '{"virtualCpuCores":1,"memoryBytes":1073741824,"diskBytes":10737418240,"replicationFactor":0,"bandwidthTier":3}'; greedy="$VM"
    for VM in "$small" "$middle" "$greedy"; do
        wait_for 1500 "VM $VM to run" vm_is "$VM" 3
        vm_is_ready "$NODE_A" "$VM" "VM $VM"
        in_vm "$NODE_A" "$VM" 'systemctl mask --now unattended-upgrades apt-daily.timer apt-daily-upgrade.timer >/dev/null 2>&1; command -v curl' >/dev/null || die "VM $VM has no curl"
    done
    # A VM has no limit until its setup is over.
    wait_for 360 "node A to limit the VM with the smallest plan" small_is_limited
    all_cards_shaped || die "not every VM's network card goes through the sharing"
    docker exec "$NODE_A" tc class show dev vms-in

    say "Busy line: a VM never gets more than its plan"
    between "plan of 10 Mbps, receiving" "$(gets "$small")" 7500 10800
    between "plan of 10 Mbps, sending" "$(sends "$small")" 7500 11500

    say "Busy line: a VM without a limit takes all it can get, over 16 connections"
    alone="$(gets "$middle")"
    in_vm "$NODE_A" "$greedy" "for i in \$(seq 16); do setsid sh -c 'while :; do curl -s -o /dev/null $SPEED_URL; sleep 1; done' >/dev/null 2>&1 </dev/null & done" || die "VM $greedy doesn't start"
    sleep 10
    beside="$(gets "$middle" 60)"
    line_diary 240
    # 5 of 25 parts, and those of the node's own VMs that need nothing now.
    part=$((line * 95 / 100 * 5 / 25))
    # The same without sharing, to see that it is what makes the difference.
    docker exec "$NODE_A" sh -c 'for d in /sys/class/net/virbr0/brif/*; do tc qdisc del dev "${d##*/}" clsact; done'
    sleep 5; without="$(gets "$middle")"
    say "Busy line: the plan of 50 Mbps gets $alone kbit/s alone, $beside next to the greedy VM and $without without sharing; its part is $part"
    [ "$alone" -gt $((part * 3 / 2)) ] || die "alone it gets hardly more than its part"
    [ "$beside" -ge $((part * 7 / 10)) ] || die "next to a greedy VM it gets less than its part"
    [ "$without" -lt $((beside * 7 / 10)) ] || die "without sharing it gets as much, so this check shows nothing"

    say "Busy line: the node's program starts again and shares the line among the running VMs"
    docker exec "$NODE_A" systemctl restart decloud-node-agent
    wait_for 300 "node A to share its line again" all_cards_shaped
    again="$(gets "$middle" 60)"
    line_diary 60
    between "plan of 50 Mbps next to the greedy VM" "$again" $((part * 7 / 10)) 52000
    between "plan of 10 Mbps next to the greedy VM" "$(gets "$small" 60)" $((part * 14 / 100)) 10800

    say "Busy line: the line has only 10 Mbps now, and nobody tells the node"
    line_is 10 || die "node A's line could not be made slower"
    wait_for 120 "node A to find out that its line is slower" all_may_get_between 3000 12000
    sleep 20; say "Busy line: now all VMs together may get $(all_may_get) kbit/s"
    # 5 of 25 parts of about 9 Mbps
    again="$(gets "$middle" 60)"
    line_diary 90
    between "plan of 50 Mbps next to the greedy VM on the slow line" "$again" 1200 9000

    say "Busy line: the line has 60 Mbps again"
    line_is 60 || die "node A's line could not be made faster"
    wait_for 240 "node A to find out that its line is faster" all_may_get_between 45000 70000
    # It is still trying how much more there is, and what is too much isn't shared.
    sleep 20; again="$(gets "$middle" 60)"
    line_diary 60
    between "plan of 50 Mbps next to the greedy VM on the fast line" "$again" $((part * 7 / 10)) 52000
    for VM in "$small" "$middle" "$greedy"; do delete_vm "$VM"; done
    docker rm -f "$SPEED_SERVER" >/dev/null
}

# Who can reach what they must not. Next to every refusal stands something that
# does answer, so that a dead network can't pass for a closed door.
recipe_isolation() {
    say "Isolation: there is no way to node B around the tunnel"
    agent_answers "$TIP" || die "node B does not answer through the tunnel"
    if agent_answers 100.64.1.21; then die "the orchestrator reached node B's carrier address directly"; fi

    say "Isolation: the relay's API is closed to the internet"
    from_internet 5443 true || die "node A does not answer on its public address"
    if from_internet 8080 true; then die "the relay's API (port 8080) is open to the internet"; fi

    # A VM's screen has no password, so only the node itself may see it.
    say "Isolation: a VM's screen is closed to the internet"
    local relay port; relay="$(relay_vm)"
    port="$(screen_port "$NODE_A" "$relay")" || die "node A's relay VM has no screen"
    screen_on "$NODE_A" 127.0.0.1 "$port" || die "the relay VM's screen does not answer on node A itself"
    if from_internet "$port" true; then die "the relay VM's screen (port $port) is open to the internet"; fi

    # Someone rents a VM and turns against its node: the node program, the key of
    # the block store, the blocks of other customers, and another VM's address
    # (the store and the node know the system VMs by their address). The address
    # it takes is a free one: the filter treats it like any other, and no real
    # owner answers in its place.
    # Node B is first as an older install left it, with Ubuntu's own ebtables.
    docker exec "$NODE_B" update-alternatives --set ebtables /usr/sbin/ebtables-nft >/dev/null || die "node B could not be set up the old way"
    new_tenant
    customer_vm lab-neighbour 0
    local neighbour="$VM" neighbour_token="$TENANT_TOKEN"
    new_tenant
    customer_vm lab-attacker 0
    wait_for 900 "VM $VM to finish its first boot" vm_settled "$NODE_B" "$VM"
    wait_for 900 "VM $neighbour to finish its first boot" vm_settled "$NODE_B" "$neighbour"

    # While a node changed its firewall, a VM that got its address could lose its network for good.
    say "Isolation: a VM keeps its network while its node changes its firewall"
    local cut old_rules boots
    cut="$(times_cut_off "$NODE_B" 10)"
    [ "$cut" -gt 0 ] || die "set up the old way, some machines should have been cut off; none was, so this check shows nothing"
    say "Isolation: set up the old way, $cut of 10 machines were cut off"
    boots="$(boot_id "$NODE_B" "$VM") $(boot_id "$NODE_B" "$neighbour")"
    docker exec "$NODE_B" bash -c 'DECLOUD_INSTALL_SOURCE_ONLY=1 . /usr/local/share/decloud/install.sh
        ensure_address_filter' || die "the installer's address filter step failed on node B"
    docker exec "$NODE_B" ebtables --version | grep -q legacy || die "node B still uses the ebtables that clashes"
    old_rules="$(docker exec "$NODE_B" sh -c 'ebtables-nft -t nat -L PREROUTING; ebtables-nft -t nat -L POSTROUTING')"
    if grep -q -- '-j libvirt-' <<<"$old_rules"; then die "old filter rules are still there: $old_rules"; fi
    cut="$(times_cut_off "$NODE_B" 30)"
    [ "$cut" = 0 ] || die "$cut of 30 machines were cut off after the installer's change"
    [ "$(boot_id "$NODE_B" "$VM") $(boot_id "$NODE_B" "$neighbour")" = "$boots" ] || die "a VM restarted during the installer's change"

    # From here on the two VMs, which were running then, have the filters that libvirt made anew.
    say "Isolation: a customer's VM gets nowhere on its own node"
    local store leases i free got
    store="$(blockstore_vm "$NODE_B")" || die "node B reports no BlockStore VM"
    leases="$(docker exec "$NODE_B" virsh net-dhcp-leases default)"
    for i in $(seq 240 254); do
        free="192.168.122.$i"
        grep -qF "$free/" <<<"$leases" || break
    done
    got="$(in_vm "$NODE_B" "$VM" "
        code() { curl -s -o /dev/null -m 10 -w '%{http_code} ' \"\$@\"; }
        host=http://192.168.122.1:5100
        dev=\$(ip -o route show default | sed 's/.* dev \([^ ]*\).*/\1/')
        code \$host/api/vms
        code \$host/api/obligations/blockstore/state
        code http://$store:5090/blocks
        ip addr add $free/24 dev \$dev || exit 1
        code --interface $free \$host/api/vms
        ip addr del $free/24 dev \$dev
        code \$host/api/vms")" || true
    # 403: reached and refused. 000: no answer at all.
    [ "$got" = "403 403 000 000 403 " ] || die "expected 403 403 000 000 403 for: the node program, the store's key, other customers' blocks, a borrowed address, the own address again; got: $got"
    got="$(docker exec "$NODE_B" curl -s -o /dev/null -m 10 -w '%{http_code}' "http://$store:5090/blocks")" || true
    [ "$got" = 403 ] || die "the block store does not answer node B itself; got: $got"

    say "Isolation: a customer's VM can't reach the screens on its node"
    port="$(screen_port "$NODE_B" "$VM")" || die "VM $VM has no screen"
    screen_on "$NODE_B" 127.0.0.1 "$port" || die "the VM's screen does not answer on node B itself"
    got="$(in_vm "$NODE_B" "$VM" "timeout 5 bash -c 'exec 3<>/dev/tcp/192.168.122.1/5100' && echo node
        timeout 5 bash -c 'exec 3<>/dev/tcp/192.168.122.1/$port' 2>/dev/null && echo screen; true")" || true
    [ "$got" = node ] || die "from a VM, only the node program must answer, not the screen; answered: $got"

    # Node B is in DeCloud's private network. Its members see each other's services there
    # (node B itself reaches all of these), so a customer's VM must not get in through its node.
    say "Isolation: a customer's VM can't get into DeCloud's private network"
    local net="${TIP%.*}" member members="" private_probe
    for member in "$net.254/8080" "$net.$DHT_OCTET/8080" "$net.$STORE_OCTET/5090" 10.20.0.1/5000; do
        wait_for 300 "node B to reach $member" reaches "$NODE_B" "$member"
        members="$members $member"
    done
    private_probe="for m in $members; do timeout 5 bash -c \"exec 3<>/dev/tcp/\$m\" 2>/dev/null && echo -n \"\$m \"; done; echo done"
    got="$(in_vm "$NODE_B" "$VM" "$private_probe")" || true
    [ "$got" = done ] || die "a customer's VM reached the private network: $got"

    # The status pages name every node and VM. Node B is a member as any node owner's is.
    say "Isolation: a node can't read the status pages of another node's system VMs"
    for member in "$net.254" "$net.$DHT_OCTET" "$net.$STORE_OCTET"; do
        wait_for 300 "the page on $member to answer the orchestrator" page_says 200 "$ORCH" "$member"
        page_says 403 "$NODE_B" "$member" || die "node B can read the status page on $member"
    done

    # Node B's own have the addresses that belong to node B's (RelaySubnetLayout in Shared).
    say "Isolation: node B's system VMs are in the private network, each at its own address"
    local subnet node; IFS=. read -r _ _ subnet node <<<"$TIP"
    for member in "10.20.$((subnet + 1)).$node" "10.20.$((subnet + 1)).$((node + 128))"; do
        wait_for 300 "the page on $member to answer the orchestrator" page_says 200 "$ORCH" "$member"
    done

    # The neighbour rents a VM on the same node with another wallet. The node itself
    # reaches both services, so they do run. A closed bridge is not enough: the host and
    # the system VMs could pass a packet on, so the attacker also sends it through them.
    say "Isolation: a customer's VM can't reach the VM of another customer on its node"
    local address
    address="$(in_vm "$NODE_B" "$neighbour" "setsid python3 -m http.server 5432 >/dev/null 2>&1 </dev/null & hostname -I | cut -d' ' -f1")"
    [[ "$address" == 192.168.122.* ]] || die "VM $neighbour has no address on its node: $address"
    local probe="for p in 22 5432; do timeout 5 bash -c \"exec 3<>/dev/tcp/$address/\$p\" 2>/dev/null && echo -n \"\$p \"; done"
    sleep 5
    got="$(docker exec "$NODE_B" sh -c "$probe; true")"
    [ "$got" = "22 5432 " ] || die "the neighbour's services do not answer on node B itself; answered: $got"
    got="$(in_vm "$NODE_B" "$VM" "
        $probe
        for c in /proc/sys/net/ipv4/conf/*/accept_redirects; do echo 0 >\$c; done
        for via in 192.168.122.1 $store; do
            ip route add $address via \$via || exit 1
            echo -n \"via \$via: \"
            $probe
            ip route del $address via \$via
        done
        echo done")" || true
    [ "$got" = "via 192.168.122.1: via $store: done" ] || die "a VM reached another customer's VM at $address; open ports: $got"

    # Port 5432 is now open to everyone, so also to the VM next door. It asks the host for
    # the public port, as it would on a node with a public address.
    say "Isolation: a port that the neighbour opens also answers the VM next to it"
    local tenant_token="$TENANT_TOKEN"
    TENANT_TOKEN="$neighbour_token"
    wait_for 300 "the orchestrator to know the neighbour's address" vm_has_address "$neighbour"
    port="$(api POST "/api/vms/$neighbour/direct-access/ports" '{"vmPort":5432,"label":"web"}' | jq -er .publicPort)" \
        || die "no custom port was opened"
    TENANT_TOKEN="$tenant_token"
    wait_for 600 "the opened port on 198.51.100.21:$port" from_internet "$port" true
    got="$(in_vm "$NODE_B" "$VM" "curl -s -o /dev/null -m 10 -w '%{http_code}' http://192.168.122.1:$port/")" || true
    [ "$got" = 200 ] || die "the neighbour's opened port $port does not answer the VM next to it; got: $got"

    delete_vm "$VM"
    TENANT_TOKEN="$neighbour_token"
    delete_vm "$neighbour"
}

# The tunnel, and what a customer's VM behind it keeps when relays fail.
recipe_network() {
    say "Network: a customer's VM runs on node B, created through the tunnel"
    new_tenant
    local vm before
    before="$(pushed_commands)"
    customer_vm lab-tenant-vm 0; vm="$VM"
    pushed_more_than "$before" || die "node B got no command pushed through the tunnel"
    # No "| grep -q": it leaves at the first match, and virsh, still writing, then counts as failed.
    [ "$(docker exec "$NODE_B" virsh domstate "$vm")" = running ] || die "node B's libvirt does not run VM $vm"

    say "Network: a custom port of that VM answers on node A's public address"
    local port
    wait_for 300 "the orchestrator to know the tenant VM's address" vm_has_address "$vm"
    port="$(api POST "/api/vms/$vm/direct-access/ports" '{"vmPort":22,"label":"ssh"}' | jq -er .publicPort)" \
        || die "no custom port was opened"
    wait_for 600 "the tenant VM's SSH server on 198.51.100.21:$port" custom_port_answers "$port"

    say "Network: the admin page gets the relay's traffic"
    wait_for 300 "the relay's traffic" relay_traffic_known

    # As releases up to v2.2.85 left them: the port rule of a VM that is gone.
    say "Network: a port rule left behind goes when node A's agent starts; the open port stays"
    local old_rule="FORWARD -p tcp -d 192.168.122.239 --dport 22 -j ACCEPT"
    docker exec "$NODE_A" iptables -I $old_rule
    docker exec "$NODE_A" systemctl restart decloud-node-agent
    wait_for 300 "the old port rule to go" no_rule "$NODE_A" "$old_rule"
    wait_for 120 "the custom port to answer after the restart" custom_port_answers "$port"

    say "Network: losing the relay (node A cut off from the lab internet)"
    docker network disconnect "$NET_INTERNET" "$NODE_A"
    wait_for 600 "node B's tunnel to lose its relay" no_handshake "$NODE_B" wg-relay
    wait_for 60 "the orchestrator to lose node B's tunnel address" unreachable "$TIP"
    wait_for 900 "the orchestrator to see node A offline" node_offline "$A_ID"
    # Node B itself still reaches the orchestrator through the NAT box, so it
    # stays online, and its VM stays where it is.
    [ "$(node_status "$B_ID")" = 1 ] || die "node B is not online during the relay outage"
    vm_is "$vm" 3 || die "the tenant VM is not running during the relay outage"
    [ "$(vm_node "$vm")" = "$B_ID" ] || die "the tenant VM was moved during the relay outage"

    say "Network: the relay comes back by itself"
    docker network connect --ip 198.51.100.21 "$NET_INTERNET" "$NODE_A"
    wait_for 900 "node B's tunnel to handshake again" handshake "$NODE_B" wg-relay
    wait_for 300 "the orchestrator to reach node B at $TIP again" agent_answers "$TIP"
    wait_for 120 "the custom port to answer again" custom_port_answers "$port"

    # A new relay VM: another address, and nothing known of the old one. Port
    # 5443 is the way of web addresses and custom domains (Caddy goes there).
    say "Network: the relay VM is replaced"
    local old_relay; old_relay="$(relay_vm)" || die "node A reports no relay VM"
    docker exec "$NODE_A" virsh destroy "$old_relay" >/dev/null
    wait_for 1800 "a new relay VM on node A" relay_replaced "$old_relay"
    wait_for 600 "the orchestrator to reach node B at $TIP through the new relay" agent_answers "$TIP"
    wait_for 120 "the custom port to answer through the new relay" custom_port_answers "$port"
    if from_internet 8080 true; then die "the new relay's API (port 8080) is open to the internet"; fi

    before="$(pushed_commands)"
    delete_vm "$vm"
    pushed_more_than "$before" || die "after the outage, node B got no command pushed through the tunnel"

    # Node A freezes as a whole: nothing answers any more and nothing refuses a
    # connection either, as when a server loses its power.
    say "Network: node C at 198.51.100.22 (public), a second relay"
    start_node "$NODE_C" lab-node-c "$NET_INTERNET" 198.51.100.22 198.51.100.22
    start_agent "$NODE_C" lab-node-c
    wait_for 3000 "lab-node-c to become ready" ready lab-node-c
    b_uses 198.51.100.21 || die "node B is not on node A's relay"

    say "Network: node A's relay goes silent; node B moves to node C's"
    docker pause "$NODE_A" >/dev/null
    wait_for 900 "node B's tunnel to go to node C" b_uses 198.51.100.22
    wait_for 300 "the orchestrator to reach node B through node C" orchestrator_reaches_b
    wait_for 900 "lab-node-b to be ready again" ready lab-node-b

    say "Network: node A comes back; node B stays where it is"
    docker unpause "$NODE_A" >/dev/null
    wait_for 900 "lab-node-a to be ready again" ready lab-node-a
    sleep 120 # eight heartbeats of node B: time enough to move it back by mistake
    b_uses 198.51.100.22 || die "node B left node C's relay when node A came back"
    orchestrator_reaches_b || die "the orchestrator lost node B when node A came back"
}

# The purpose of the BlockStore: a node dies for good, and its VM comes back
# on another node from the blocks that node's store already holds.
recipe_lost_node() {
    say "Lost node: a VM on node B with one copy, and one that has to stay with it"
    new_tenant
    local vm second; customer_vm lab-copied-vm 1; vm="$VM"
    vm_beside "$vm" lab-beside-vm 1; second="$VM"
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
    wait_for 1800 "a full copy of the second VM" confirmed_from "$second" 1

    say "Lost node: node B is lost for good; the VM is rebuilt on another node"
    docker kill "$NODE_B" >/dev/null
    wait_for 900 "the orchestrator to see node B offline" node_offline "$B_ID"
    local blocks; blocks="$(manifest "$vm" 'm.ConfirmedChunkMap.map(c => c[1]).join("\n")' | sort -u)"
    wait_for 1800 "VM $vm to run on another node" moved_from "$vm" "$B_ID"
    local new="$NODE_A"
    [ "$(vm_node "$vm")" = "$A_ID" ] || new="$NODE_C"
    wait_for 600 "the rebuilt VM to boot" vm_answers "$new" "$vm"

    say "Lost node: every block and every file is the same"
    docker exec -i "$new" python3 -c "$(cat "$HERE/check-blocks.py")" "$(blockstore_vm "$new")" <<<"$blocks" \
        || die "blocks of VM $vm are missing or different"
    local after; after="$(in_vm "$new" "$vm" "$SAME_FILES")" || true
    [ "$after" = "$files" ] || die "files of VM $vm changed in the rebuild: $after"
    say "$(head -n 1 <<<"$files") files are the same"

    wait_for 1800 "the second VM to run on another node" moved_from "$second" "$B_ID"
    [ "$(vm_node "$second")" = "$(vm_node "$vm")" ] || die "the two VMs that have to stay together came back on different nodes"
    wait_for 600 "the second VM to boot" vm_answers "$new" "$second"
    say "Both came back together"
}

# --- Migration: a VM of node B moves to node A, by the calls of the website.
move_step() { api GET "/api/vms/$1" | jq -r '.vm.move.step // "none"'; }
move_at() { [[ "$(move_step "$1")" == $2 ]]; } # move_at <vm id> <pattern of steps>
migrate() { # migrate <vm id> <node id> <when I say so: true|false> [<size as JSON>]
    api POST "/api/vms/$1/migration" "$(jq -n --arg n "$2" --argjson w "$3" --argjson s "${4:-null}" \
        '{constraints:[], nodeId:$n, whenISaySo:$w, size:$s}')" >/dev/null || die "the migration of VM $1 didn't start"
}
size() { jq -n --argjson c "$1" --argjson m "$2" --argjson d "$3" \
    '{virtualCpuCores:$c, memoryBytes:($m*1048576), diskBytes:($d*1073741824)}'; } # <cores> <memory in MB> <disk in GB>
# What the system inside sees: the kernel keeps some memory for itself, and the disk has a boot partition.
has_size() { # has_size <node container> <vm id> <cores> <memory in MB> <disk in GB>
    local seen; seen="$(in_vm "$1" "$2" 'echo $(nproc) $(free -m | awk "/^Mem/{print \$2}") $(df -BM --output=size / | tail -1 | tr -dc 0-9)')" || return 1
    say "VM $2 sees: $seen (cores, MB of memory, MB on /)"
    read -r cores memory disk <<<"$seen"
    (( cores == $3 && memory > $4 * 80 / 100 && memory <= $4 && disk > $5 * 1024 * 85 / 100 && disk <= $5 * 1024 ))
}
runs_on() { [ "$(vm_node "$1")" = "$2" ] && vm_is "$1" 3 && move_at "$1" none; }
port_of() { api GET "/api/vms/$1/direct-access" | jq -er '.portMappings[] | select(.vmPort == 22) | .publicPort'; }
port_answers() { local port; port="$(port_of "$1")" && custom_port_answers "$port"; }
vm_gone_from() { local names; names="$(docker exec "$1" virsh list --all --name)" && [[ "$names" != *"$2"* ]]; }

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
    docker rm -f "$NODE_A" "$NODE_B" "$NODE_C" "$NAT" "$SPEED_SERVER" >/dev/null 2>&1 || true
    if [ -f "$RUN_DIR/stack.env" ]; then
        # The lab orchestrator holds the lab network; dev/decloud-dev up makes a plain one again.
        lab_compose rm -sf orchestrator caddy >/dev/null 2>&1 || true
    fi
    docker network rm "$NET_CARRIER" "$NET_INTERNET" >/dev/null 2>&1 || true
    rm -f "$LAB_ENV"
    say "Lab removed (the dev stack itself: dev/decloud-dev down)"
}

# cmd_up <recipe>: a fresh lab, then the recipe.
# A VM moves to another node on its owner's request, and nothing on its disk is
# lost: not when it is cancelled, and not when the new node dies on the way.
recipe_migration() {
    say "Migration: a VM without copies on node B, behind the NAT box"
    new_tenant
    local vm files boot; customer_vm lab-moving-vm 0; vm="$VM"
    wait_for 900 "VM $vm to finish its first boot" vm_settled "$NODE_B" "$vm"
    files="$(in_vm "$NODE_B" "$vm" "$NOTE_FILES")" || die "noting the files of VM $vm failed"
    [ "$(head -n 1 <<<"$files")" -gt 1000 ] || die "too few files to compare in VM $vm: $files"
    boot="$(boot_id "$NODE_B" "$vm")"
    wait_for 300 "the orchestrator to know the VM's address" vm_has_address "$vm"
    api POST "/api/vms/$vm/direct-access/ports" '{"vmPort":22,"label":"ssh"}' >/dev/null || die "no custom port was opened"
    wait_for 600 "the VM's SSH server on its custom port" port_answers "$vm"

    say "Size: more on the same node, and the system inside uses it"
    sign_in; migrate "$vm" "$B_ID" false "$(size 2 1536 12)"
    wait_for 600 "VM $vm to run with its new size" runs_on "$vm" "$B_ID"
    [ "$(api GET "/api/vms/$vm" | jq -r '.vm.spec.virtualCpuCores')" = 2 ] || die "VM $vm kept its old size"
    wait_for 300 "the VM to boot with its new size" booted_again "$NODE_B" "$vm" "$boot"
    has_size "$NODE_B" "$vm" 2 1536 12 || die "the system in VM $vm doesn't have the new size"
    [ "$(in_vm "$NODE_B" "$vm" "$SAME_FILES")" = "$files" ] || die "files of VM $vm changed with its size"
    wait_for 600 "the custom port to answer again" port_answers "$vm"
    boot="$(boot_id "$NODE_B" "$vm")"

    say "Migration: cancelled once the copy is there; the VM never stopped"
    sign_in; migrate "$vm" "$A_ID" true
    wait_for 2400 "node A to have a copy" move_at "$vm" Ready
    api DELETE "/api/vms/$vm/migration" >/dev/null || die "the migration was not cancelled"
    runs_on "$vm" "$B_ID" || die "after the cancelled migration, VM $vm is not simply running on node B"
    [ "$(boot_id "$NODE_B" "$vm")" = "$boot" ] || die "the cancelled migration restarted VM $vm"

    # Written when the copy is already there, so only the last copy can hold it.
    say "Migration: to node A, with a restart while it is copied, a change made after the copy, and a new size"
    sign_in; migrate "$vm" "$A_ID" true "$(size 1 1024 14)"
    wait_for 600 "a copy round to read the VM's disk" copy_round_on "$NODE_B" "$vm"
    api POST "/api/vms/$vm/action" '{"action":2}' >/dev/null || die "the restart was refused"
    copy_round_on "$NODE_B" "$vm" || die "the copy round was over before the restart reached VM $vm"
    wait_for 300 "VM $vm to boot again" booted_again "$NODE_B" "$vm" "$boot"
    wait_for 120 "node B to say that VM $vm has restarted" restart_done "$vm"
    [ "$(api GET "/api/vms/$vm" | jq -r '.vm.stoppedAt')" = null ] || die "the restart of VM $vm counted as a stop"
    wait_for 2400 "node A to have a copy again" move_at "$vm" Ready
    in_vm "$NODE_B" "$vm" 'echo late >/root/late' || die "writing into VM $vm failed"
    api POST "/api/vms/$vm/migration/switch" >/dev/null || die "the switch-over was refused"
    wait_for 2400 "VM $vm to run on node A" runs_on "$vm" "$A_ID"
    say "$(api GET "/api/vms/$vm" | jq -r '.vm.statusMessage')"
    wait_for 600 "the VM to boot on node A" vm_answers "$NODE_A" "$vm"
    [ "$(in_vm "$NODE_A" "$vm" "$SAME_FILES")" = "$files" ] || die "files of VM $vm changed in the migration"
    [ "$(in_vm "$NODE_A" "$vm" 'cat /root/late')" = late ] || die "VM $vm lost the change made before it was shut down"
    wait_for 120 "the system in VM $vm to use its new size" has_size "$NODE_A" "$vm" 1 1024 14
    wait_for 600 "the custom port to answer on node A" port_answers "$vm"
    wait_for 600 "node B to delete its own" vm_gone_from "$NODE_B" "$vm"

    say "Migration: back to node B, which is lost while the VM is off"
    sign_in; migrate "$vm" "$B_ID" false
    wait_for 2400 "the VM to be shut down for the last copy" move_at "$vm" "@(LastCopy|Starting)"
    docker kill "$NODE_B" >/dev/null
    wait_for 1500 "VM $vm to run on node A again" runs_on "$vm" "$A_ID"
    wait_for 600 "the VM to boot again" vm_answers "$NODE_A" "$vm"
    [ "$(in_vm "$NODE_A" "$vm" "$SAME_FILES")" = "$files" ] || die "files of VM $vm changed in the failed migration"

    say "$(head -n 1 <<<"$files") files are the same"
}

# export_of <vm id> <file>: has the image made and downloads it into node A, with one break.
export_state() { api GET "/api/vms/$1/export" | jq -r '.state + " " + (.error // "")'; }
export_ready() {
    local state; state="$(export_state "$1")" || return 1
    [[ "$state" != Failed* ]] || die "the image of VM $1 failed: $state"
    [[ "$state" == Ready* ]]
}
export_of() {
    local url about; api POST "/api/vms/$1/export" >/dev/null || die "the export of VM $1 was refused"
    wait_for 1800 "the image of VM $1" export_ready "$1"
    about="$(api GET "/api/vms/$1/export")"
    url="$ORCH_URL$(api POST "/api/vms/$1/export/link" | jq -r .url)"
    curl -sS "$url" | head -c 50000000 >"$RUN_DIR/export.qcow2" || true  # broken off
    curl -fsS -C - -o "$RUN_DIR/export.qcow2" "$url" || die "the download of VM $1 did not go on"
    [ "$(sha256sum <"$RUN_DIR/export.qcow2" | cut -d' ' -f1)" = "$(jq -r .sha256 <<<"$about")" ] || die "the image of VM $1 arrived damaged"
    say "Image of $(stat -c %s "$RUN_DIR/export.qcow2") bytes"
    docker exec -i "$NODE_A" sh -c "cat >$2" <"$RUN_DIR/export.qcow2"
    rm -f "$RUN_DIR/export.qcow2"
    MAC="$(jq -r .macAddress <<<"$about")"
}
# plain_machine <name> <image> <mac>: plain QEMU, with what the VM's page tells the owner to set.
plain_machine() {
    docker exec "$NODE_A" qemu-system-x86_64 -name "$1" -daemonize -display none -enable-kvm -cpu host -M q35 -m 1024 \
        -drive "file=$2,format=qcow2,if=virtio" -netdev user,id=net -device "virtio-net-pci,netdev=net,mac=$3" \
        -device virtio-serial -chardev "socket,path=/tmp/$1.agent,server=on,wait=off,id=agent" \
        -device virtserialport,chardev=agent,name=org.qemu.guest_agent.0 -pidfile "/tmp/$1.pid" || die "plain QEMU did not start"
    wait_for 600 "the image to start on plain QEMU" vm_answers "$NODE_A" "/tmp/$1.agent"
}

# An owner takes their VM elsewhere: the image starts on a machine without DeCloud.
recipe_export() {
    say "Export: a VM on node B, behind the NAT box"
    new_tenant
    local vm files boot; customer_vm lab-exported-vm 0; vm="$VM"
    wait_for 900 "VM $vm to finish its first boot" vm_settled "$NODE_B" "$vm"
    files="$(in_vm "$NODE_B" "$vm" "$NOTE_FILES")" || die "noting the files of VM $vm failed"
    [ "$(head -n 1 <<<"$files")" -gt 1000 ] || die "too few files to compare in VM $vm: $files"
    boot="$(boot_id "$NODE_B" "$vm")"

    say "Export: while the VM runs and writes"
    in_vm "$NODE_B" "$vm" 'nohup sh -c "while sleep 0.2; do date +%s%N >>/root/ticks; done" >/dev/null 2>&1 &' || die "VM $vm does not write"
    export_of "$vm" /tmp/running.qcow2
    [ "$(boot_id "$NODE_B" "$vm")" = "$boot" ] || die "the export restarted VM $vm"
    if copy_round_on "$NODE_B" "$vm"; then die "VM $vm still writes beside its disk"; fi
    plain_machine running /tmp/running.qcow2 "$MAC"
    [ "$(in_vm "$NODE_A" /tmp/running.agent "$SAME_FILES")" = "$files" ] || die "files changed in the image"
    wait_for 120 "the image to have a network" in_vm "$NODE_A" /tmp/running.agent 'ip -4 addr | grep -q "inet 10\.0\.2\."'

    say "Export: once more when it is stopped, with a change made after the first"
    in_vm "$NODE_B" "$vm" 'echo late >/root/late; sync' || die "writing into VM $vm failed"
    sign_in; api POST "/api/vms/$vm/action" '{"action":1}' >/dev/null || die "the stop was refused"
    wait_for 600 "VM $vm to stop" vm_is "$vm" 7
    export_of "$vm" /tmp/stopped.qcow2
    plain_machine stopped /tmp/stopped.qcow2 "$MAC"
    [ "$(in_vm "$NODE_A" /tmp/stopped.agent "$SAME_FILES")" = "$files" ] || die "files changed in the second image"
    [ "$(in_vm "$NODE_A" /tmp/stopped.agent 'cat /root/late')" = late ] || die "the second image lacks the last change"
    # What the VM wrote while its first image was made is on its disk, without a gap.
    in_vm "$NODE_A" /tmp/stopped.agent 'awk "NR>1 && \$1-p > 5e9 {exit 1} {p=\$1} END {if (NR<20) exit 1}" /root/ticks' \
        || die "VM $vm lost what it wrote during the export"

    say "Export: the VM itself starts again, and its image goes with it"
    api POST "/api/vms/$vm/action" '{"action":0}' >/dev/null || die "the start was refused"
    wait_for 600 "VM $vm to run again" vm_answers "$NODE_B" "$vm"
    delete_vm "$vm"
    if docker exec "$NODE_B" test -e "/var/lib/decloud/vms/$vm/export.qcow2"; then die "the image of the deleted VM $vm is still there"; fi

    say "$(head -n 1 <<<"$files") files are the same in both images"
}

# --- Snapshots: a disk of a moment, kept by the block store of another node.
snapshot() { api GET "/api/vms/$1/snapshots" | jq -e --arg id "$2" ".snapshots[] | select(.id == \$id) | $3"; } # snapshot <vm id> <id> <jq on it>
snapshot_ready() {
    [ "$(snapshot "$1" "$2" .state)" != '"Failed"' ] || die "the snapshot of VM $1 failed: $(snapshot "$1" "$2" .error)"
    [ "$(snapshot "$1" "$2" .state)" = '"Ready"' ]
}
take_snapshot() { # take_snapshot <vm id> <name>: its id in SNAPSHOT
    SNAPSHOT="$(api POST "/api/vms/$1/snapshots" "$(jq -n --arg n "$2" '{name:$n, copies:1}')" | jq -r .)"
    [ -n "$SNAPSHOT" ] || die "the snapshot of VM $1 was refused"
    wait_for 3600 "the snapshot $2 to be ready" snapshot_ready "$1" "$SNAPSHOT"
    say "Snapshot $2: $(api GET "/api/vms/$1/snapshots" | jq -c --arg id "$SNAPSHOT" '.snapshots[] | select(.id == $id) | {blocks, copiesNow, perHour, mostPerHour}')"
}
went_back() {
    local vm; vm="$(api GET "/api/vms/$1")"
    jq -e '.vm.move == null' <<<"$vm" >/dev/null || return 1
    jq -e 'any(.vm.messages[]; .text | startswith("The VM went back to the snapshot"))' <<<"$vm" >/dev/null \
        || die "VM $1 did not go back: $(jq -r '.vm.messages[-1].text' <<<"$vm")"
}
# vm_from <vm id> <snapshot id> <name>: its id in VM, its node container in ON, once it has booted.
vm_from() {
    VM="$(api POST "/api/vms/$1/snapshots/$2/vm" "$(jq -n --arg n "$3" '{name:$n}')" | jq -r .)"
    [ -n "$VM" ] || die "no VM was made from the snapshot"
    wait_for 2400 "VM $VM to run" vm_is "$VM" 3
    ON="$NODE_A"; [ "$(vm_node "$VM")" = "$A_ID" ] || ON="$NODE_B"
    wait_for 600 "VM $VM to boot" vm_answers "$ON" "$VM"
    wait_for 300 "the orchestrator to know the address of VM $VM" vm_has_address "$VM"
}
# Two VMs with one disk must not be one machine to the network.
who_is() { in_vm "$1" "$2" 'cat /etc/machine-id; hostname -I | cut -d" " -f1; cat /etc/ssh/ssh_host_ed25519_key.pub | cut -d" " -f2'; }

recipe_snapshots() {
    say "Snapshots: a VM without copies on node B, behind the NAT box"
    new_tenant
    local vm files boot first second twin; customer_vm lab-snapshot-vm 0; vm="$VM"
    wait_for 900 "VM $vm to finish its first boot" vm_settled "$NODE_B" "$vm"
    files="$(in_vm "$NODE_B" "$vm" "$NOTE_FILES")" || die "noting the files of VM $vm failed"
    [ "$(head -n 1 <<<"$files")" -gt 1000 ] || die "too few files to compare in VM $vm: $files"
    boot="$(boot_id "$NODE_B" "$vm")"

    say "Snapshots: one is taken while the VM runs and writes"
    in_vm "$NODE_B" "$vm" 'nohup sh -c "while sleep 0.2; do date +%s%N >>/root/ticks; done" >/dev/null 2>&1 &' || die "VM $vm does not write"
    take_snapshot "$vm" whole; first="$SNAPSHOT"
    [ "$(boot_id "$NODE_B" "$vm")" = "$boot" ] || die "the snapshot restarted VM $vm"
    in_vm "$NODE_B" "$vm" 'awk "NR>1 && \$1-p > 5e9 {exit 1} {p=\$1} END {if (NR<20) exit 1}" /root/ticks' \
        || die "VM $vm stood still during the snapshot"

    say "Snapshots: files are deleted, and a second one costs only what changed"
    in_vm "$NODE_B" "$vm" 'rm -rf /usr/share /root/lab.bin; echo late >/root/late; sync' || die "deleting files in VM $vm failed"
    if in_vm "$NODE_B" "$vm" "$SAME_FILES" >/dev/null; then die "nothing was deleted, so going back would prove nothing"; fi
    sign_in; take_snapshot "$vm" damaged; second="$SNAPSHOT"
    snapshot "$vm" "$second" '.perHour > 0 and .perHour < .mostPerHour / 2' >/dev/null || die "the second snapshot costs more than what changed"

    sign_in; say "Snapshots: the VM goes back to the first"
    api POST "/api/vms/$vm/snapshots/$first/go-back" >/dev/null || die "going back was refused"
    wait_for 2400 "VM $vm to go back" went_back "$vm"
    wait_for 600 "VM $vm to boot with its old disk" vm_answers "$NODE_B" "$vm"
    [ "$(in_vm "$NODE_B" "$vm" "$SAME_FILES")" = "$files" ] || die "files of VM $vm are not back"
    if in_vm "$NODE_B" "$vm" 'test -e /root/late'; then die "VM $vm still has what was written after the snapshot"; fi

    sign_in; say "Snapshots: a new VM from the first, next to the one it was taken of"
    vm_from "$vm" "$first" lab-snapshot-twin; twin="$VM"; local twin_on="$ON"
    [ "$(in_vm "$ON" "$twin" "$SAME_FILES")" = "$files" ] || die "files of the new VM $twin differ"
    [ "$(in_vm "$NODE_B" "$vm" "$SAME_FILES")" = "$files" ] || die "the first VM changed with the new one"

    sign_in; say "Snapshots: the first VM is deleted, its snapshots stay, and another VM is made from one"
    delete_vm "$vm"
    api GET /api/vms/deleted-with-snapshots | jq -e --arg id "$vm" 'any(.[]; .id == $id and .snapshots == 2)' >/dev/null || die "the snapshots of the deleted VM are not listed"
    vm_from "$vm" "$first" lab-snapshot-again
    [ "$(in_vm "$ON" "$VM" "$SAME_FILES")" = "$files" ] || die "files of VM $VM, made after the first was deleted, differ"
    local one two; one="$(who_is "$twin_on" "$twin")"; two="$(who_is "$ON" "$VM")"
    say "Two VMs from one snapshot, on $twin_on and $ON:"; paste <(echo "$one") <(echo "$two")
    [ "$(sed -n 1p <<<"$one")" != "$(sed -n 1p <<<"$two")" ] || die "both VMs have the same machine id"
    [ "$twin_on" != "$ON" ] || [ "$(sed -n 2p <<<"$one")" != "$(sed -n 2p <<<"$two")" ] || die "both VMs have the same address"

    sign_in; say "Snapshots: they are deleted"
    api DELETE "/api/vms/$vm/snapshots/$first" >/dev/null || die "the first snapshot was not deleted"
    api DELETE "/api/vms/$vm/snapshots/$second" >/dev/null || die "the second snapshot was not deleted"
    say "$(head -n 1 <<<"$files") files are the same"
}

# --- Encrypted copies. The wallet's side is the website's own code, in open-copies.mts.
website() { docker run --rm -i -v "$HERE/../../src/Orchestrator/wwwroot-next:/web" -v "$HERE:/lab:ro" -w /web node:22-slim "$@"; }
wallet_copies() { # wallet_copies <private key> <what open-copies.mts does>...
    local signature; signature="$(cast wallet sign --private-key "$1" "DeCloud VM Password Encryption Key v1")"; shift
    website node --experimental-strip-types --no-warnings /lab/open-copies.mts "$signature" "$@"
}
opened_by_owner() { [ "$(api GET "/api/vms/$1" | jq -r .vm.copyReaders)" = OrchestratorAndOwner ]; }
locks_waiting() { [ "$(api GET "/api/vms/$1/copy-key" | jq length)" -ge "$2" ]; } # locks_waiting <vm id> <how many>
read_copies() { # read_copies <node container> <vm id> <text that must not be readable>: how many keys the blocks have
    manifest "$2" 'm.ConfirmedChunkMap.map(c => c[1]).join("\n")' | sort -u \
        | docker exec -i "$1" python3 -c "$(cat "$HERE/read-copies.py")" "$(blockstore_vm "$1")" "$3"
}

# Whoever only keeps the copies of a VM can't read them. The orchestrator opens them for a new
# node by itself, and if its own key is lost, the wallet of the VM's owner still does.
recipe_copy_encryption() {
    say "Encrypted copies: the owner signs once, as on the website; a VM on node A, its copy on node B"
    website npm ci --ignore-scripts --no-audit --no-fund >/dev/null || die "the website's packages were not installed"
    new_tenant
    api PUT /api/user/me/copy-public-key "$(jq -n --arg k "$(wallet_copies "$TENANT_KEY" public-key)" '{publicKey:$k}')" >/dev/null \
        || die "the owner's public key was refused"
    local vm files version secret; customer_vm lab-secret-vm 1 "$A_ID"; vm="$VM"
    wait_for 900 "VM $vm to finish its first boot" vm_settled "$NODE_A" "$vm"
    files="$(in_vm "$NODE_A" "$vm" "$NOTE_FILES")" || die "noting the files of VM $vm failed"
    [ "$(head -n 1 <<<"$files")" -gt 1000 ] || die "too few files to compare in VM $vm: $files"
    secret="lab-secret-$(openssl rand -hex 16)"
    in_vm "$NODE_A" "$vm" "yes $secret | head -c 3000000 >/root/secret; sync" || die "writing into VM $vm failed"
    # It has to be found on the VM's own disk: otherwise not finding it in the copies says nothing.
    in_vm "$NODE_A" "$vm" "echo 3 >/proc/sys/vm/drop_caches; grep -qa $secret /dev/vda" || die "the secret isn't on the disk of VM $vm"

    wait_for 1200 "the first version of the copy" manifest_exists "$vm"
    version="$(( $(manifest "$vm" m.Version) + 2 ))"
    in_vm "$NODE_A" "$vm" 'date >/root/second; sync' || die "writing into VM $vm failed"
    wait_for 3600 "a full copy of version $version or later" confirmed_from "$vm" "$version"
    wait_for 600 "the website to say who can open the copies" opened_by_owner "$vm"
    say "Encrypted copies: node B keeps them and can't read them"
    read_copies "$NODE_B" "$vm" "$secret" >/dev/null || die "node B can read copies of VM $vm"

    say "Encrypted copies: the VM moves to node B, and the orchestrator opens them"
    sign_in; migrate "$vm" "$B_ID" false
    wait_for 2400 "VM $vm to run on node B" runs_on "$vm" "$B_ID"
    wait_for 600 "the VM to boot on node B" vm_answers "$NODE_B" "$vm"
    [ "$(in_vm "$NODE_B" "$vm" "$SAME_FILES")" = "$files" ] || die "files of VM $vm changed in the migration"

    say "Encrypted copies: what changes on node B gets a key that node A never had"
    version="$(( $(manifest "$vm" m.Version) + 2 ))"
    in_vm "$NODE_B" "$vm" 'echo late >/root/late; sync' || die "writing into VM $vm failed"
    wait_for 3600 "a full copy of version $version or later on node A" confirmed_from "$vm" "$version"
    local keys; keys="$(read_copies "$NODE_A" "$vm" "$secret")" || die "node A can read copies of VM $vm"
    [ "$keys" = 2 ] || die "the blocks of VM $vm have $keys keys, not 2"

    say "Encrypted copies: node B and the orchestrator's key are lost; the VM waits for its owner"
    docker kill "$NODE_B" >/dev/null
    sed -i '/^COPY_PRIVATE_KEY=/d' "$RUN_DIR/stack.env"
    echo "COPY_PRIVATE_KEY=$(openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 | openssl pkcs8 -topk8 -nocrypt -outform DER | base64 -w0)" >>"$RUN_DIR/stack.env"
    # Its tunnel stays up: it belongs to Caddy's container. Only the files are in the replaced one.
    docker cp "$ORCH:/etc/wireguard" "$RUN_DIR/wireguard" >/dev/null
    lab_compose up -d --wait --no-deps orchestrator
    docker cp "$RUN_DIR/wireguard" "$ORCH:/etc/" >/dev/null
    rm -r "$RUN_DIR/wireguard"
    sign_in
    wait_for 1500 "the new node to ask for both keys" locks_waiting "$vm" 2
    sleep 30
    [ "$(api GET "/api/vms/$vm" | jq -r .vm.status)" = 2 ] || die "VM $vm doesn't wait for its owner"
    local locks; locks="$(api GET "/api/vms/$vm/copy-key" | jq -r '.[]')"
    if wallet_copies "0x$(openssl rand -hex 32)" open "$vm" <<<"$locks" >/dev/null 2>&1; then die "another wallet opened the copies"; fi
    if api POST "/api/vms/$vm/copy-key" "$(jq -n --arg k "$(openssl rand -base64 32)" '{key:$k}')" >/dev/null 2>&1; then die "a wrong key was accepted"; fi

    say "Encrypted copies: the owner's wallet opens them"
    local key; for key in $(wallet_copies "$TENANT_KEY" open "$vm" <<<"$locks"); do
        api POST "/api/vms/$vm/copy-key" "$(jq -n --arg k "$key" '{key:$k}')" >/dev/null || die "the owner's key was refused"
    done
    wait_for 1800 "VM $vm to run on node A" moved_from "$vm" "$B_ID"
    wait_for 600 "the rebuilt VM to boot" vm_answers "$NODE_A" "$vm"
    [ "$(in_vm "$NODE_A" "$vm" "$SAME_FILES")" = "$files" ] || die "files of VM $vm changed in the rebuild"
    [ "$(in_vm "$NODE_A" "$vm" 'cat /root/late')" = late ] || die "VM $vm lost what was written on node B"
    say "$(head -n 1 <<<"$files") files are the same"
}

# --- System VM updates. A version is the template in the orchestrator's database,
# so the lab makes one by changing that. "good" is the original in a higher revision.
# new_version <role> <mongosh update that breaks it, or nothing>
new_version() {
    docker exec "$MONGO" mongosh --quiet decloud_dev --eval "
        const good = db.lab_good_versions, all = db.vmTemplates, slug = 'system-$1';
        const now = all.findOne({Slug: slug});
        if (!good.findOne({Slug: slug})) good.insertOne(now);
        const next = good.findOne({Slug: slug});
        next.Revision = NumberInt(now.Revision + 1);
        all.replaceOne({_id: now._id}, next);
        const broken = ${2:-null};
        if (broken) all.updateOne({_id: now._id}, {\$set: broken});" >/dev/null || die "no new version of the $1 VM was made"
}
# Its address stays the same in the list, so the id tells which VM it is.
system_vm() { # system_vm <node container> <Relay|Dht|BlockStore>
    on_node "$1" -fsS -m 5 http://localhost/api/vms \
        | jq -er --arg r "$2" '[.[] | select(.spec.role == $r) | .vmId][0]'
}
update_waits() { # update_waits <node container> <role name>
    on_node "$1" -fsS -m 5 http://localhost/api/dashboard/obligations \
        | jq -e --arg r "$2" 'any(.obligations[]; .roleName == $r and .updateWaiting)' >/dev/null
}
offered() { # offered <node container> <role name>: the node has the newest version of the role
    local want; want="$(docker exec "$MONGO" mongosh --quiet decloud_dev --eval \
        "print(db.vmTemplates.findOne({Slug: 'system-${2,,}'}).Revision)")"
    docker exec "$1" grep -q "System template \[${2,,}\] r$want updated" /var/log/decloud/agent.log
}
update_system_vms() { docker exec "$1" /usr/local/bin/decloud system-vms update; }
blocks_are_there() { # blocks_are_there <node container> <vm id>
    manifest "$2" 'm.ConfirmedChunkMap.map(c => c[1]).join("\n")' | sort -u \
        | docker exec -i "$1" python3 -c "$(cat "$HERE/check-blocks.py")" "$(blockstore_vm "$1")" \
        | tail -5  # a store that is still starting would fill the log with every block
}

# restart_like_wsl <node container>: every program is gone at once, but Windows keeps the kernel. The
# VMs' bridge stays behind in it, and libvirt can't start their network while it is there.
restart_like_wsl() {
    docker exec "$1" bash -c '
        touch /dev/dxg  # how the node program knows that it runs in WSL
        systemctl stop decloud-node-agent libvirtd.socket libvirtd-ro.socket libvirtd-admin.socket libvirtd
        pkill -9 qemu-system; pkill -9 dnsmasq
        while pgrep qemu-system >/dev/null; do sleep 1; done
        rm -rf /run/libvirt/network /run/libvirt/qemu
        systemctl start libvirtd && sleep 10
        [ -d /sys/class/net/virbr0 ] && [ -z "$(virsh net-list --name | xargs)" ] && [ -z "$(virsh list --name | xargs)" ]' \
        || die "the restart did not leave the node without its VM network"
    docker exec "$1" systemctl start decloud-node-agent
}
kept_and_answers() { # kept_and_answers <node container> <vm id>
    docker exec "$1" virsh dominfo "$2" >/dev/null 2>&1 || die "the node replaced its system VM $2 instead of starting it"
    vm_answers "$1" "$2"
}

# System VMs change their version only when the operator says so, during
# maintenance, and a bad version ends with the old VM at work again. A restart
# of the node replaces none of them.
recipe_system_vm_update() {
    say "Update: a node says itself how its system VMs are doing"
    local c; for c in "$NODE_A" "$NODE_B"; do
        docker cp -q "$ROOT/DeCloud.NodeAgent/cli/decloud" "$c:/usr/local/bin/decloud"
        docker exec "$c" mkdir -p /usr/local/share/decloud
        docker cp -q "$ROOT/DeCloud.NodeAgent/cli/system-vms-check.py" "$c:/usr/local/share/decloud/system-vms-check.py"
        docker exec "$c" chmod 755 /usr/local/bin/decloud
    done
    wait_for 300 "node A to find its system VMs well" docker exec "$NODE_A" /usr/local/bin/decloud system-vms check
    local report; report="$(docker exec "$NODE_A" /usr/local/bin/decloud system-vms check)" || die "node A finds fault with its system VMs: $report"
    docker exec "$NODE_A" /usr/local/bin/decloud system-vms check --details || die "the details of node A's system VMs failed"
    [ "$(grep -cE '^(Relay|DHT|Store) +✓ works' <<<"$report")" = 3 ] || die "node A's report lacks a system VM"

    say "Update: after a restart that leaves the VM network broken, node B starts its system VMs again"
    local kept_dht kept_store; kept_dht="$(system_vm "$NODE_B" Dht)"; kept_store="$(system_vm "$NODE_B" BlockStore)"
    restart_like_wsl "$NODE_B"
    wait_for 600 "node B's DHT VM to answer" kept_and_answers "$NODE_B" "$kept_dht"
    wait_for 600 "node B's store VM to answer" kept_and_answers "$NODE_B" "$kept_store"
    wait_for 600 "node B to be ready again" ready lab-node-b
    report="$(docker exec "$NODE_B" /usr/local/bin/decloud system-vms check || true)"; echo "$report"
    [ "$(grep -c 'the VM started again by itself' <<<"$report")" = 2 ] || die "node B's report hides that its VMs started again"

    say "Update: a VM on node B, behind node A's relay, with its copy on node A"
    new_tenant
    local vm; customer_vm lab-customer-vm 1; vm="$VM"
    wait_for 900 "VM $vm to finish its first boot" vm_settled "$NODE_B" "$vm"
    wait_for 300 "the orchestrator to know the VM's address" vm_has_address "$vm"
    api POST "/api/vms/$vm/direct-access/ports" '{"vmPort":22,"label":"ssh"}' >/dev/null || die "no custom port was opened"
    wait_for 600 "the VM's SSH server on its custom port" port_answers "$vm"
    wait_for 3600 "a full copy on node A" confirmed_from "$vm" 1
    local relay dht store; relay="$(system_vm "$NODE_A" Relay)"; dht="$(system_vm "$NODE_A" Dht)"; store="$(system_vm "$NODE_A" BlockStore)"

    say "Update: a new version waits, and the node refuses it while it takes VMs"
    new_version dht
    new_version blockstore "{'ExposedPorts.0.Port': NumberInt(5999)}"  # never passes its checks
    wait_for 300 "node A to be offered the new versions" offered "$NODE_A" BlockStore
    wait_for 120 "node A to show that the DHT has an update" update_waits "$NODE_A" Dht
    if update_system_vms "$NODE_A"; then die "node A updated its system VMs while it was logged in"; fi
    [ "$(system_vm "$NODE_A" Dht)" = "$dht" ] || die "the DHT VM was replaced without the operator"

    sign_in; say "Update: a store that fails its checks gives way to the old one, with every block"
    docker exec "$NODE_A" /usr/local/bin/decloud logout || die "node A could not log out"
    if update_system_vms "$NODE_A"; then die "a store that fails its checks counted as updated"; fi
    [ "$(system_vm "$NODE_A" Dht)" != "$dht" ] || die "the DHT VM was not updated"
    [ "$(system_vm "$NODE_A" BlockStore)" = "$store" ] || die "the old store is not back"
    wait_for 300 "the old store to have every block" blocks_are_there "$NODE_A" "$vm"

    sign_in; say "Update: the store is updated; a relay whose program never starts leaves the old one alone"
    new_version blockstore
    new_version relay "{CloudInitTemplate: '#cloud-config\n'}"
    wait_for 300 "node A to be offered the store" offered "$NODE_A" BlockStore
    wait_for 300 "node A to be offered the relay" offered "$NODE_A" Relay
    if update_system_vms "$NODE_A"; then die "a relay that never started counted as updated"; fi
    [ "$(system_vm "$NODE_A" BlockStore)" != "$store" ] || die "the store was not updated"
    [ "$(system_vm "$NODE_A" Relay)" = "$relay" ] || die "the old relay is gone"
    blocks_are_there "$NODE_A" "$vm" || die "the updated store lacks blocks"
    port_answers "$vm" || die "the VM behind the old relay does not answer"

    sign_in; say "Update: the relay is updated, and what is behind it comes back"
    new_version relay
    wait_for 300 "node A to be offered the relay" offered "$NODE_A" Relay
    # Every second, from outside: does the customer's port answer?
    local gap="$RUN_DIR/lab-relay-gap"; : >"$gap"
    ( while [ -e "$gap" ]; do port_answers "$vm" && echo up >>"$gap" || echo "down $(date +%s)" >>"$gap"; sleep 1; done ) &
    local watch=$!
    update_system_vms "$NODE_A" || die "the relay was not updated"
    [ "$(system_vm "$NODE_A" Relay)" != "$relay" ] || die "the relay was not replaced"
    wait_for 300 "the customer's port to answer through the new relay" port_answers "$vm"
    sleep 5
    say "The customer's port was away for about $(awk '/^down/ {if (!f) f=$2; l=$2} END {print f ? l - f + 1 : 0}' "$gap") seconds"
    rm -f "$gap"; wait "$watch" || true
    wait_for 300 "node B's tunnel to the new relay" b_uses 198.51.100.21
    wait_for 300 "the orchestrator to reach node B again" orchestrator_reaches_b
    docker exec "$NODE_A" /usr/local/bin/decloud login || die "node A could not log in again"

    # Node B's store and DHT VMs are off for a moment, with the customer's VM next to them.
    sign_in; say "Update: a customer's VM can't get the keys while node B's system VMs change"
    in_vm "$NODE_B" "$vm" "nohup sh -c 'while true; do for r in dht blockstore relay; do
        curl -s -o /dev/null -m 5 -w \"%{http_code}\n\" http://192.168.122.1:5100/api/obligations/\$r/state; done; sleep 0.2
        done' >/root/keys 2>/dev/null </dev/null &" || die "the customer's VM did not start asking"
    dht="$(system_vm "$NODE_B" Dht)"; store="$(system_vm "$NODE_B" BlockStore)"
    docker exec "$NODE_B" /usr/local/bin/decloud logout || die "node B could not log out"
    update_system_vms "$NODE_B" || die "node B's system VMs were not updated"
    [ "$(system_vm "$NODE_B" Dht)" != "$dht" ] && [ "$(system_vm "$NODE_B" BlockStore)" != "$store" ] \
        || die "node B kept an old system VM"
    local answers; answers="$(in_vm "$NODE_B" "$vm" 'sort /root/keys | uniq -c')"
    grep -q ' 403$' <<<"$answers" || die "the customer's VM was never refused, so it proves nothing: $answers"
    if grep -q ' 2..$' <<<"$answers"; then die "the customer's VM got a system VM's keys: $answers"; fi
}

# --- Security: what a stranger on the internet tries.
# The host name of a VM's web address, and a visitor's request to it through Caddy,
# with the path exactly as written (curl would tidy ".." away).
site_host() { api GET "/api/central-ingress/vm/$1" | jq -er '.defaultUrl | sub("^https://"; "") | sub("/.*"; "")'; }
visit() { # visit <host> <path> [curl options]: prints the answer's body, then its status on a last line
    local host="$1" path="$2"; shift 2
    curl -sk -m 20 --path-as-is --resolve "$host:8443:127.0.0.1" -w '\n%{http_code}' "$@" "https://$host:8443$path"
}
status_of() { tail -n 1 <<<"$1"; }
site_answers() { [ "$(visit "$1" /marker.txt | head -n 1)" = "$2" ]; }
serve_site() { # serve_site <vm id> <text>: a page of our own on the VM's website (port 80)
    # The VM's image may bring a web server of its own on port 80: then the page goes into its folder.
    in_vm "$NODE_B" "$1" "pid=\$(ss -Hltnp 'sport = :80' | sed -n 's/.*pid=\\([0-9]*\\).*/\\1/p' | head -n 1)
        if [ -n \"\$pid\" ]; then cd \"\$(readlink /proc/\$pid/cwd)\" && echo $2 >marker.txt; exit; fi
        mkdir -p /srv/site && cd /srv/site && echo $2 >marker.txt &&
        { setsid python3 -m http.server 80 >/dev/null 2>&1 </dev/null & sleep 2; }" || die "no website in VM $1"
}
# node_login <user> <command>: from the internet into node A's SSH server, with the lab's certificate
node_login() {
    docker exec "$NAT" ssh -i /tmp/lab-key -o CertificateFile=/tmp/lab-key-cert.pub -o BatchMode=yes -o ConnectTimeout=8 \
        -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o LogLevel=ERROR "$1@198.51.100.21" "$2"
}
agent_log_has() { docker exec "$NODE_B" grep -qF "$1" /var/log/decloud/agent.log; }

# Attacks from the internet. A visitor of a VM's web address controls the path of a
# request that Caddy passes to the node. The node must serve that VM's website with
# it and nothing else, however the path is written. Next to every refusal stands
# something that does answer, so that a dead route can't pass for a closed door.
recipe_security() {
    say "Security: two customers' websites on node B, one public, one switched off"
    new_tenant
    customer_vm lab-private 0
    local private="$VM" private_token="$TENANT_TOKEN"
    new_tenant
    customer_vm lab-shop 0
    local shop="$VM" host private_host
    wait_for 900 "VM $shop to finish its first boot" vm_settled "$NODE_B" "$shop"
    wait_for 900 "VM $private to finish its first boot" vm_settled "$NODE_B" "$private"
    serve_site "$shop" lab-shop-home
    serve_site "$private" lab-private-home
    wait_for 300 "the orchestrator to know the shop's address" vm_has_address "$shop"
    host="$(site_host "$shop")" || die "VM $shop has no web address"
    ( wait_for 300 "https://$host to show the shop" site_answers "$host" lab-shop-home ) || {
        echo "lab: the address answered: $(visit "$host" /marker.txt 2>&1 | head -c 600)" >&2
        echo "lab: the VM itself answers on its node: $(in_vm "$NODE_B" "$shop" 'curl -s -m 5 http://127.0.0.1/marker.txt; ss -ltn | grep -c ":80 "' 2>&1)" >&2
        echo "lab: node B through the tunnel: $(agent_answers "$TIP" && echo answers)" >&2
        die "https://$host does not show the shop"
    }

    local shop_token="$TENANT_TOKEN"
    TENANT_TOKEN="$private_token"
    private_host="$(site_host "$private")" || die "VM $private has no web address"
    wait_for 300 "https://$private_host to show the private site" site_answers "$private_host" lab-private-home
    api POST "/api/central-ingress/vm/$private/disable" >/dev/null || die "the web address of VM $private was not turned off"
    TENANT_TOKEN="$shop_token"
    wait_for 120 "https://$private_host to be gone" eval "! site_answers $private_host lab-private-home"

    # ".." inside the shop's own site is harmless and must keep working.
    say "Security: a path with \"..\" inside the shop's own site still works"
    site_answers "$host" lab-shop-home || die "the shop stopped answering"
    [ "$(visit "$host" /a/b/../../marker.txt | head -n 1)" = lab-shop-home ] || die "/a/b/../../marker.txt does not lead to the shop's file"

    # Six steps up from /api/vms/<id>/proxy/http/80 is the root of the node's API.
    say "Security: no path from the shop's address leads into the node's own API"
    ssh-keygen -q -t ed25519 -N '' -f "$RUN_DIR/lab-attack" <<<y >/dev/null
    local key up target method path body got code spelling
    key="$(cat "$RUN_DIR/lab-attack.pub")"
    local -a targets=(
        "GET|api/commands/health|"
        "GET|api/vms|"
        "POST|api/commands/receive|$(jq -cn --arg vm "$shop" '{commandId:"lab-attack", type:3, payload:({vmId:$vm}|tojson), requiresAck:false}')"
        "POST|api/ssh/sign-certificate|$(jq -cn --arg k "$key" '{certificateId:"lab-attack", publicKey:$k, principals:["root"], validitySeconds:3600, extensions:{}}')"
        "GET|api/vms/$private/proxy/http/80/marker.txt|"
        "GET|api/vms/$shop/proxy/http/22/|"
        "GET|api/vms/$shop/proxy/health/22|"
        "GET|api/vms/$shop/terminal?ip=192.168.122.1&user=root&password=x|"
    )
    for spelling in '../' '%2e%2e/' '.%2e/' '%2E%2E/' '..%2f' '%2e%2e%2f'; do
        up="$spelling$spelling$spelling$spelling$spelling$spelling"
        for target in "${targets[@]}"; do
            IFS='|' read -r method path body <<<"$target"
            got="$(visit "$host" "/$up$path" -X "$method" ${body:+-H 'Content-Type: application/json' -d "$body"})" || true
            code="$(status_of "$got")"
            # 403 is the node's refusal. Where a spelling stays inside the shop's own site,
            # the shop's web server says that it has no such page (404) or takes no POST (501).
            case "$code" in
                403|404|501) ;;
                *) die "$method /$up$path through the shop's address answered $code: $(head -c 300 <<<"$got")" ;;
            esac
            # Written plainly the path does arrive at the endpoint, so the answer must be the node's refusal.
            if [ "$spelling" = '../' ] && [ "$code" != 403 ]; then
                die "$method /$up$path: expected the node's refusal (403), got $code"
            fi
            if grep -q 'lab-private-home\|ssh-ed25519-cert' <<<"$got"; then die "$method /$up$path gave away: $(head -c 300 <<<"$got")"; fi
        done
    done
    agent_log_has 'Refused POST /api/commands/receive' || die "the attacks never arrived at node B (nothing refused in its log)"
    if agent_log_has 'lab-attack'; then die "node B took a command or signed a certificate for the attacker (lab-attack in its log)"; fi
    vm_is "$shop" 3 || die "VM $shop no longer runs after the attacks"

    say "Security: a visitor can't bring a key of their own"
    for key in 'X-DeCloud-Agent-Key: 00' 'X-DeCloud-Tenant-Key: 00'; do
        got="$(visit "$host" "/../../../../../../api/commands/health" -H "$key")" || true
        [ "$(status_of "$got")" = 403 ] || die "with the header '$key' the node answered $(status_of "$got")"
    done
    # A wrong proof from the visitor is replaced by Caddy's own, and never reaches the VM.
    [ "$(visit "$host" /marker.txt -H 'X-DeCloud-Tenant-Key: 00' | head -n 1)" = lab-shop-home ] || die "a visitor's own header broke the shop"

    say "Security: the orchestrator passes nobody on to a node by a header"
    got="$(curl -s -m 20 -H "X-DeCloud-Subdomain: ${host%%.*}" "$ORCH_URL/marker.txt")" || true
    if grep -q lab-shop-home <<<"$got"; then die "the orchestrator forwarded a visitor to the shop by the X-DeCloud-Subdomain header"; fi

    say "Security: node A's API refuses the internet without the key"
    for path in /api/commands/health /api/vms "/api/vms/$shop/proxy/http/80/"; do
        got="$(docker exec "$NAT" curl -sk -m 8 -o /dev/null -w '%{http_code}' -H 'X-DeCloud-Tenant-Key: 00' "https://198.51.100.21:5443$path")" || true
        [ "$got" = 403 ] || die "node A answered $got to https://198.51.100.21:5443$path from the internet"
    done
    got="$(docker exec "$NAT" curl -s -m 8 -o /dev/null -w '%{http_code}' http://198.51.100.21:5100/api/vms)" || true
    [ "$got" = 403 ] || [ "$got" = 000 ] || die "node A's plain port 5100 answered $got to the internet"

    # An address proves nothing. Anything on a node that passes traffic on makes a
    # stranger arrive from 127.0.0.1: here a plain forward, as Windows has on a WSL
    # node. Before, the node took that caller for its own machine and listed its VMs.
    say "Security: a caller who arrives from 127.0.0.1 is not the node's own machine"
    docker exec "$NODE_A" systemd-run --quiet --unit lab-forward --socket-property=ListenStream=0.0.0.0:5199 \
        /lib/systemd/systemd-socket-proxyd 127.0.0.1:5100 || die "could not start the forward on node A"
    wait_for 30 "the forward on node A" from_internet 5199 true
    for path in /api/vms /api/dashboard/summary /api/node/snapshot /api/system-vms/relay/proxy/; do
        got="$(docker exec "$NAT" curl -s -m 8 -o /dev/null -w '%{http_code}' "http://198.51.100.21:5199$path")" || true
        [ "$got" = 403 ] || die "through a forward on node A, $path answered $got to the internet"
        got="$(docker exec "$NODE_A" curl -s -m 8 -o /dev/null -w '%{http_code}' "http://127.0.0.1:5100$path")" || true
        [ "$got" = 403 ] || die "node A answered $got at $path to a call from 127.0.0.1 that proved nothing"
    done
    got="$(docker exec "$NAT" curl -s -m 8 -o /dev/null -w '%{http_code}' -X DELETE "http://198.51.100.21:5199/api/vms/$shop")" || true
    [ "$got" = 403 ] || die "through a forward on node A, deleting a VM answered $got"
    docker exec "$NODE_A" systemctl stop lab-forward.socket lab-forward.service 2>/dev/null || true

    say "Security: the node's tools come through a socket that only root opens"
    got="$(on_node "$NODE_A" -s -m 8 -o /dev/null -w '%{http_code}' http://localhost/api/vms)" || true
    [ "$got" = 200 ] || die "root got $got through node A's socket"
    docker exec "$NODE_A" sh -c 'id lab-nobody >/dev/null 2>&1 || useradd -r -s /bin/sh lab-nobody'
    if docker exec -u lab-nobody "$NODE_A" curl -s -m 8 -o /dev/null --unix-socket /run/decloud/agent.sock http://localhost/api/vms; then
        die "a user without root rights reached node A's program through its socket"
    fi
    docker cp -q "$ROOT/DeCloud.NodeAgent/cli/decloud" "$NODE_A:/usr/local/bin/decloud" && docker exec "$NODE_A" chmod 755 /usr/local/bin/decloud
    docker exec "$NODE_A" /usr/local/bin/decloud api /api/vms | grep -qF "$(relay_vm)" \
        || die "the decloud command no longer reaches node A's program"

    # The web dashboard: one signature of the wallet the node was registered with.
    say "Security: the web dashboard opens for the owner's wallet, and only to look"
    local page=http://localhost:5100 jar=/tmp/lab-dashboard-cookies ask nonce text key
    key="$(sed -n 's/^lab_node_a_PRIVATE_KEY=//p' "$LAB_ENV")"; [ -n "$key" ] || die "no key of node A's wallet in $LAB_ENV"
    dashboard() { docker exec "$NODE_A" curl -s -m 8 -b "$jar" -c "$jar" "$@"; }
    sign_in_with() { # sign_in_with <private key>: prints the node's answer code
        ask="$(dashboard "$page/api/dashboard/session")"
        nonce="$(jq -er .nonce <<<"$ask")" && text="$(jq -er .text <<<"$ask")" || die "node A hands out no sign-in text: $ask"
        jq -n --arg n "$nonce" --arg s "$(cast wallet sign --private-key "$1" "$text")" '{nonce:$n, signature:$s}' \
            | docker exec -i "$NODE_A" curl -s -m 8 -b "$jar" -c "$jar" -o /dev/null -w '%{http_code}' \
                -X POST -H 'Content-Type: application/json' -d @- "$page/api/dashboard/session"
    }
    docker exec "$NODE_A" rm -f "$jar"
    got="$(dashboard -o /dev/null -w '%{http_code}' "$page/")"
    [ "$got" = 200 ] || die "node A's dashboard page answered $got before sign-in; it should show the sign-in"
    got="$(dashboard -o /dev/null -w '%{http_code}' -H 'Host: attacker.example' "$page/")"
    [ "$got" = 403 ] || die "node A answered $got under a foreign host name"
    got="$(sign_in_with "$TENANT_KEY")"
    [ "$got" = 401 ] || die "node A answered $got to a sign-in with a wallet that does not own it"
    got="$(dashboard -o /dev/null -w '%{http_code}' "$page/api/dashboard/summary")"
    [ "$got" = 403 ] || die "after a refused sign-in node A's dashboard data answered $got"
    got="$(sign_in_with "$key")"
    [ "$got" = 200 ] || die "node A answered $got to a sign-in with its owner's wallet"
    for path in /api/dashboard/summary /api/vms /api/node/snapshot; do
        got="$(dashboard -o /dev/null -w '%{http_code}' "$page$path")"
        [ "$got" = 200 ] || die "signed in as the owner, $path answered $got"
    done
    got="$(dashboard -o /dev/null -w '%{http_code}' "$page/api/system-vms/relay/proxy/")"
    [ "$got" != 403 ] || die "signed in as the owner, the relay's page is refused"
    for call in "DELETE /api/vms/$shop" "POST /api/vms/$shop/stop" "POST /api/orchestrator/evaluate" "GET /api/vms/$shop"; do
        got="$(dashboard -o /dev/null -w '%{http_code}' -X "${call% *}" -H 'Content-Type: application/json' -d '{}' "$page${call#* }")"
        [ "$got" = 403 ] || die "the owner's browser session got $got for $call; it may only look"
    done
    vm_is "$shop" 3 || die "the shop's VM no longer runs after the dashboard checks"
    got="$(dashboard -o /dev/null -w '%{http_code}' -X DELETE "$page/api/dashboard/session")"
    got="$(dashboard -o /dev/null -w '%{http_code}' "$page/api/dashboard/summary")"
    [ "$got" = 403 ] || die "after signing out node A's dashboard data answered $got"

    site_answers "$host" lab-shop-home || die "the shop no longer answers after the attacks"

    # Nodes once let certificates signed with their own key log in: as the user "decloud"
    # with a shell, and under any other name too. Node A is set up that way, as an old
    # install left it, and the logins are shown to work. Then the installer takes it out.
    say "Security: nobody logs in to a node with a certificate"
    docker exec "$NODE_A" grep -q DECLOUD_INSTALL_SOURCE_ONLY /usr/local/share/decloud/install.sh \
        || die "this NodeAgent's install.sh does not remove the certificate login yet"
    docker exec "$NODE_A" bash -c '
        set -e
        test -f /etc/ssh/decloud_ca
        useradd -r -m -s /bin/bash -d /home/decloud decloud && usermod -p "*" decloud
        printf "\n# DeCloud SSH CA\nTrustedUserCAKeys /etc/ssh/decloud_ca.pub\n\n# DeCloud user configuration\nMatch User decloud\n    PasswordAuthentication no\n    PubkeyAuthentication yes\n    AuthorizedKeysFile none\n" >>/etc/ssh/sshd_config
        ssh-keygen -A >/dev/null && mkdir -p /run/sshd
        systemctl restart ssh 2>/dev/null || /usr/sbin/sshd' || die "node A could not be set up the old way"
    docker exec "$NAT" sh -c 'rm -f /tmp/lab-key*; ssh-keygen -q -t ed25519 -N "" -f /tmp/lab-key'
    docker exec "$NAT" cat /tmp/lab-key.pub | docker exec -i "$NODE_A" sh -c 'cat >/tmp/lab-key.pub &&
        ssh-keygen -q -s /etc/ssh/decloud_ca -I lab-attack -n decloud,root -V +1h /tmp/lab-key.pub && cat /tmp/lab-key-cert.pub' \
        | docker exec -i "$NAT" sh -c 'cat >/tmp/lab-key-cert.pub'
    wait_for 60 "node A's SSH server" from_internet 22 true
    got="$(node_login decloud 'id -un')"
    [ "$got" = decloud ] || die "set up the old way, the certificate should open a shell as decloud; got: $got"
    got="$(node_login root 'id -u')"
    [ "$got" = 0 ] || die "set up the old way, a certificate named root should log in as root; got: $got"

    docker exec "$NODE_A" bash -c 'DECLOUD_INSTALL_SOURCE_ONLY=1 . /usr/local/share/decloud/install.sh
        remove_ssh_certificate_login && setup_ssh_ca' >/dev/null || die "the installer's removal failed on node A"
    from_internet 22 true || die "node A's SSH server no longer answers after the removal"
    for got in decloud root; do
        if node_login "$got" true >/dev/null; then die "after the removal the certificate still logs in to node A as $got"; fi
    done
    docker exec "$NODE_A" sh -c '! id decloud >/dev/null 2>&1 && ! test -e /etc/ssh/decloud_ca && test -s /etc/ssh/decloud_ca.pub' \
        || die "node A still has the decloud user or the private signing key, or lost the public key VMs are told about"
    got="$(on_node "$NODE_A" -s -o /dev/null -m 8 -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' http://localhost/api/ssh/sign-certificate)" || true
    [ "$got" = 404 ] || die "node A still has an endpoint that signs certificates (answered $got to the node itself)"

    delete_vm "$shop"
    TENANT_TOKEN="$private_token"
    delete_vm "$private"
}

# --- Private connections: WireGuard inside the VMs, set up by their nodes. One
# VM for each system we offer calls a database VM, from its own node and from
# the other one, before and after that VM moves.
line_vm() { # line_vm <name> <node id> <spec as JSON> [<template id>]: a VM that is being made; its id in VM
    VM="$(api POST /api/vms "$(jq -n --arg n "$2" --arg name "$1" --argjson spec "$3" --arg t "${4:-}" '{name:$name, nodeId:$n,
        templateId:(if $t == "" then null else $t end), spec:$spec}')" | jq -r .vmId)"
    [ -n "$VM" ] && [ "$VM" != null ] || die "VM $1 was not created"
}
vm_is_ready() { # vm_is_ready <node container> <vm id> <what it is>
    (wait_for 600 "$3 to finish its first boot" vm_settled "$1" "$2") && return
    docker exec "$1" sh -c "tr -d '\033' </var/lib/decloud/vms/$2/console.log | tail -n 70" || true
    die "$3 doesn't answer its node or never finished its first boot"
}
lines_are() { api GET "/api/solutions/$1" | tee "$RUN_DIR/lines.json" | jq -e --arg s "$2" '.health.lines | length > 0 and all(.state == $s)' >/dev/null; }
wait_for_lines() { # wait_for_lines <seconds> <solution id> <what>
    (wait_for "$1" "$3" lines_are "$2" up) || die "$3: $(jq -c '.health.lines[] | select(.state != "up")' "$RUN_DIR/lines.json")"
}
line_gets() { [ "$(in_vm "$1" "$2" "curl -s -m 10 http://$3:$4/f | wc -c")" = 5000000 ]; }
why_no_line() { # why_no_line <node container> <calling vm id>: what each side sees
    local node
    in_vm "$1" "$2" 'wg show decloud; ip route; grep "# decloud" /etc/hosts' || true
    for node in "$NODE_A" "$NODE_B"; do
        echo "== $node"
        docker exec "$node" sh -c 'iptables -t nat -S DECLOUD_PORT_FWD; conntrack -L -p udp 2>/dev/null | grep -v "dport=53 "' || true
    done
}
nothing_left() { api GET "/api/vms/$1" | jq -e '.vm.lines == null' >/dev/null; }
# What a program in the calling VM does: address and login come from the one file.
LINE_SQL='of() { grep "_5432_$1=" /etc/decloud/connections.env | cut -d= -f2; }
    PGPASSWORD="$(of PASSWORD)" PGCONNECT_TIMEOUT=10 psql -h "$(of HOST)" -p "$(of PORT)" -U "$(of USER)" -d "$(of DATABASE)" -tAqc'

recipe_lines() {
    say "Lines: a database VM from our template on node B, and a caller for each system we offer"
    new_tenant
    local images=() nodes=() ids=() image
    # Debian first: psql for the database is installed in the first caller.
    for image in $(curl -fsS "$ORCH_URL/api/system/images" | jq -r '.data | sort_by(.id != "debian-12") | .[] | .id + "|" + .byArchitecture.amd64.url'); do
        curl -fsSIL -m 60 -o /dev/null "${image#*|}" || { say "Lines: NOT TESTED, no image to download for ${image%%|*}"; continue; }
        images+=("${image%%|*}")
        if (( ${#images[@]} % 2 )); then nodes+=("$NODE_A"); ids+=("$A_ID"); else nodes+=("$NODE_B"); ids+=("$B_ID"); fi
    done
    [ "${#images[@]}" -gt 2 ] || die "too few systems to test: ${images[*]}"
    local small='{virtualCpuCores:1, memoryBytes:1073741824, diskBytes:10737418240, replicationFactor:0' callers=() silent=() other db i c host solution id boot
    line_vm lab-db "$B_ID" "$(jq -n "$small, imageId:\"debian-12\"} | .virtualCpuCores = 2 | .memoryBytes = 2147483648 | .diskBytes = 21474836480")" \
        "$(api GET /api/marketplace/templates/postgresql | jq -r .id)"; db="$VM"
    for i in "${!images[@]}"; do line_vm "lab-${images[i]//./-}" "${ids[i]}" "$(jq -n "$small, imageId:\"${images[i]}\"}")"; callers+=("$VM"); done
    wait_for 1500 "VM $db to run" vm_is "$db" 3
    vm_is_ready "$NODE_B" "$db" "the database VM"
    for i in "${!images[@]}"; do
        wait_for 900 "${images[i]} to run" vm_is "${callers[i]}" 3
        # One system that never gets ready doesn't keep the others from being tested; the recipe fails for it at the end.
        (vm_is_ready "${nodes[i]}" "${callers[i]}" "${images[i]}") && { other="$i"; continue; }
        silent+=("${images[i]}"); unset "images[i]" "callers[i]"
    done
    [ -n "${callers[0]:-}" ] && [ "$other" != 0 ] || die "too few systems got ready"
    in_vm "$NODE_B" "$db" 'mkdir -p /srv/f; head -c 5000000 /dev/urandom >/srv/f/f
        for p in 8000 8001; do
            printf "[Service]\nExecStart=/usr/bin/python3 -m http.server %s -d /srv/f\n[Install]\nWantedBy=multi-user.target\n" $p >/etc/systemd/system/files-$p.service
            systemctl enable -q --now files-$p
        done' || die "no service in the database VM"
    # On its own in the VM: Debian's automatic updates can keep the package tools busy for longer than in_vm waits.
    in_vm "$NODE_A" "${callers[0]}" 'nohup apt-get -o DPkg::Lock::Timeout=-1 -qy install postgresql-client >/root/psql.log 2>&1 </dev/null &' || die "the first caller doesn't answer"
    (wait_for 1200 "psql in the first caller" in_vm "$NODE_A" "${callers[0]}" 'command -v psql') \
        || { in_vm "$NODE_A" "${callers[0]}" 'tail -30 /root/psql.log; ps -ef | tail -25; curl -sSI -m 10 http://deb.debian.org | head -3; ip -br a; uptime' || true; die "no psql in the first caller"; }

    say "Lines: every caller may reach port 8000; the first one also the database"
    solution="$(jq -n --arg db "$db" '{name:"Lines", rules:[], parts:[{name:"db", vmId:$db}], lines:[{from:"c0", to:"db", port:5432}]}')"
    for i in "${!images[@]}"; do
        solution="$(jq --arg n "c$i" --arg id "${callers[i]}" '.parts += [{name:$n, vmId:$id}] | .lines += [{from:$n, to:"db", port:8000}]' <<<"$solution")"
    done
    wait_for 300 "the orchestrator to know the database VM's address" vm_has_address "$db"
    apply_solution "$solution"; id="$SOLUTION"
    wait_for_lines 900 "$id" "all lines to be up"
    host="$(jq -r '.health.lines[0].address' "$RUN_DIR/lines.json")"
    every_caller() { # every_caller <seconds> <when>
        local i
        for i in "${!images[@]}"; do
            (wait_for "$1" "${images[i]} to get 5 MB $2" line_gets "${nodes[i]}" "${callers[i]}" "$host" 8000) \
                || { why_no_line "${nodes[i]}" "${callers[i]}"; die "${images[i]} doesn't get its data $2"; }
            if line_gets "${nodes[i]}" "${callers[i]}" "$host" 8001; then die "${images[i]} reached a port without a line"; fi
            say "Lines: ${images[i]} on ${nodes[i]##*-} gets its data $2, and only on its port"
        done
    }
    every_caller 60 "over its line"
    in_vm "$NODE_A" "${callers[0]}" "$LINE_SQL 'create table notes(text text)' && $LINE_SQL \"insert into notes values ('kept')\"" \
        || die "the caller can't use the database with its own login"
    # 28: no answer at all. The database would hang up at once.
    in_vm "${nodes[other]}" "${callers[other]}" "curl -s -m 5 http://$host:5432; [ \$? = 28 ]" || die "a caller without a line to the database got through to it"

    say "Lines: after a restart the line and the name are there by themselves"
    boot="$(boot_id "$NODE_A" "${callers[0]}")"
    api POST "/api/vms/${callers[0]}/action" '{"action":2}' >/dev/null || die "the restart was refused"
    wait_for 300 "the caller to boot again" booted_again "$NODE_A" "${callers[0]}" "$boot"
    wait_for 180 "the line after the restart" line_gets "$NODE_A" "${callers[0]}" "$host" 8000

    say "Lines: the database moves to node A, and every line follows"
    sign_in; migrate "$db" "$A_ID" false
    wait_for 2400 "VM $db to run on node A" runs_on "$db" "$A_ID"
    wait_for 600 "the VM to boot on node A" vm_answers "$NODE_A" "$db"
    every_caller 300 "after the move"
    [ "$(in_vm "$NODE_A" "${callers[0]}" "$LINE_SQL 'select text from notes'")" = kept ] || die "the caller lost its login or its data with the move"

    say "Lines: without the solution, nothing is left in any VM"
    api DELETE "/api/solutions/$id" >/dev/null || die "the solution was not deleted"
    for c in "$db" "${callers[@]}"; do wait_for 300 "VM $c to have no lines" nothing_left "$c"; done
    if line_gets "$NODE_A" "${callers[0]}" "$host" 8000; then die "the line still works"; fi
    in_vm "$NODE_A" "$db" "! ip link show decloud 2>/dev/null && ! grep -q '# decloud\$' /etc/hosts &&
        [ \"\$(cd /; runuser -u postgres -- psql -d decloud -tAc \"select count(*) from pg_roles where rolname like 'line\\_%' and rolcanlogin\")\" = 0 ] &&
        [ \"\$(cd /; runuser -u postgres -- psql -d decloud -tAc 'select text from notes')\" = kept ]" \
        || die "something of the lines is left in the database VM, or data is gone"
    [ "${#silent[@]}" = 0 ] || die "everything passed, except for the systems that never got ready: ${silent[*]}"
}

# --- Upgrades: a VM is brought to a newer version of its template, by scripts that run in it.
as_admin() { # as_admin <api's arguments>...: the orchestrator's throwaway wallet is also its admin
    local TENANT_KEY TENANT TENANT_TOKEN
    TENANT_KEY="$(. "$RUN_DIR/stack.env"; echo "$ORCHESTRATOR_PRIVATE_KEY")"
    TENANT="$(cast wallet address --private-key "$TENANT_KEY")"
    sign_in; api "$@"
}
publish() { # publish <template id>
    api PATCH "/api/marketplace/templates/$1/publish" >/dev/null &&
        as_admin POST "/api/marketplace/templates/$1/approve" "$(api GET "/api/marketplace/templates/$1" | jq '{updatedAt}')" >/dev/null \
        || die "template $1 was not published"
}
# A page on port 8080 that says which version the VM has.
page_template() { # page_template: a template's first version; its id in TEMPLATE
    TEMPLATE="$(api POST /api/marketplace/templates/create "$(jq -n --arg slug "lab-$(openssl rand -hex 4)" '
        {virtualCpuCores:1, memoryBytes:1073741824, diskBytes:10737418240} as $spec | {name:"Lab page", slug:$slug, version:"1.0.0",
        description:"Test template", category:"dev-tools", minimumSpec:$spec, recommendedSpec:$spec,
        exposedPorts:[{port:8080, protocol:"http", description:"Page", readinessCheck:{strategy:1, httpPath:"/version", timeoutSeconds:300}}],
        roleCloudInit:"#cloud-config
write_files:
  - path: /srv/page/version
    content: one
  - path: /etc/systemd/system/page.service
    content: |
      [Service]
      ExecStart=/usr/bin/python3 -m http.server 8080 -d /srv/page
      [Install]
      WantedBy=multi-user.target
runcmd:
  - systemctl enable --now page
"}')" | jq -r .template.id)"
    [ -n "$TEMPLATE" ] && [ "$TEMPLATE" != null ] || die "the template was not created"
    publish "$TEMPLATE"
}
next_version() { # next_version <template id> <version> <script> [<artifact as JSON>]
    local draft id
    draft="$(api POST "/api/marketplace/templates/$1/revise")" || die "no new version of template $1"
    id="$(jq -r .id <<<"$draft")"
    [ -z "${4:-}" ] || api POST "/api/marketplace/templates/$id/artifacts" "$4" >/dev/null || die "the file was not added to the template"
    api PUT "/api/marketplace/templates/$id" "$(jq --arg v "$2" --arg s "$3" '.version = $v | .upgradeScript = $s' <<<"$draft")" >/dev/null \
        || die "version $2 was not saved"
    publish "$id"
}
services_ready() { api GET "/api/vms/$1" | jq -e '.vm.services | length > 1 and all(.status == "Ready")' >/dev/null; }
upgrade() { # upgrade <vm id> <number of the version>
    services_ready "$1" || wait_for 300 "the services of VM $1 to be ready" services_ready "$1"
    api POST "/api/vms/$1/upgrade" "{\"toNumber\":$2}" >/dev/null || die "the upgrade was refused"
}
upgrade_ended() { api GET "/api/vms/$1" | jq -e '.vm.upgrade == null and .vm.move == null' >/dev/null; }
has_version() { # has_version <node container> <vm id> <version> <what its page says>
    [ "$(api GET "/api/vms/$2" | jq -r .vm.templateVersion)" = "$3" ] || die "VM $2 counts as another version than $3: $(api GET "/api/vms/$2" | jq -c '.vm | {templateVersion, upgradeFailure, last: .messages[-1].text}')"
    wait_for 300 "the page of VM $2" in_vm "$1" "$2" "curl -fsS -m 5 http://127.0.0.1:8080/version | grep -qx $4"
}
script_runs() { in_vm "$1" "$2" 'grep -qs . /root/runs'; } # script_runs <node container> <vm id>

recipe_upgrade() {
    say "Upgrade: a VM on each node, from two templates"
    new_tenant
    local one two first second files boot spec='{"virtualCpuCores":1,"memoryBytes":1073741824,"diskBytes":10737418240,"replicationFactor":0}'
    page_template; one="$TEMPLATE"; line_vm lab-upgrade "$B_ID" "$spec" "$one"; first="$VM"
    page_template; two="$TEMPLATE"; line_vm lab-upgrade-broken "$A_ID" "$spec" "$two"; second="$VM"
    wait_for 1500 "VM $first to run" vm_is "$first" 3
    wait_for 1500 "VM $second to run" vm_is "$second" 3
    vm_is_ready "$NODE_B" "$first" "the first VM"; vm_is_ready "$NODE_A" "$second" "the second VM"
    has_version "$NODE_B" "$first" 1.0.0 one

    # The script brings a file of the template, and is in the middle when the node's program restarts.
    say "Upgrade: one that works, though the node's program restarts in the middle"
    next_version "$one" 2.0.0 'echo run >>/root/runs
sleep 60
curl -fsS -o /srv/page/version "${ARTIFACT_URL:version}"' '{"name":"version", "type":3, "content":"two\n"}'
    boot="$(boot_id "$NODE_B" "$first")"
    upgrade "$first" 2
    wait_for 1800 "the script to run in VM $first" script_runs "$NODE_B" "$first"
    [ "$(boot_id "$NODE_B" "$first")" = "$boot" ] || die "VM $first restarted before its script was done"
    docker exec "$NODE_B" systemctl restart decloud-node-agent
    wait_for 1200 "the upgrade to end" upgrade_ended "$first"
    has_version "$NODE_B" "$first" 2.0.0 two
    [ "$(in_vm "$NODE_B" "$first" 'wc -l </root/runs')" = 1 ] || die "the script ran more than once"
    booted_again "$NODE_B" "$first" "$boot" || die "VM $first did not restart after the script"
    api GET "/api/vms/$first/snapshots" | jq -e '.snapshots | length == 1 and .[0].keptUntil != null' >/dev/null || die "the old disk was not kept"

    sign_in; say "Upgrade: one whose script fails, after it deleted a lot"
    files="$(in_vm "$NODE_B" "$first" "$NOTE_FILES")" || die "noting the files of VM $first failed"
    next_version "$one" 3.0.0 'find /usr/share /srv/page -type f -delete
echo late >/root/late
echo "there is no version three"
exit 1'
    # One snapshot at a time: that of the first upgrade may still be on its way to the other node.
    wait_for 3600 "the first snapshot to be ready" snapshot_ready "$first" "$(api GET "/api/vms/$first/snapshots" | jq -r '.snapshots[0].id')"
    sign_in; upgrade "$first" 3
    wait_for 2400 "the upgrade to end" upgrade_ended "$first"
    wait_for 600 "VM $first to boot with its old disk" vm_answers "$NODE_B" "$first"
    has_version "$NODE_B" "$first" 2.0.0 two
    api GET "/api/vms/$first" | jq -e '.vm.upgradeFailure.output | contains("there is no version three")' >/dev/null || die "the owner doesn't see what the script wrote"
    [ "$(in_vm "$NODE_B" "$first" "$SAME_FILES")" = "$files" ] || die "files of VM $first are not back"
    if in_vm "$NODE_B" "$first" 'test -e /root/late'; then die "VM $first still has what the failed script wrote"; fi

    sign_in; say "Upgrade: one after which the VM doesn't start any more"
    files="$(in_vm "$NODE_A" "$second" "$NOTE_FILES")" || die "noting the files of VM $second failed"
    next_version "$two" 2.0.0 'find /boot -type f -delete
echo done'
    upgrade "$second" 2
    wait_for 3600 "the upgrade to end" upgrade_ended "$second"
    wait_for 600 "VM $second to boot with its old disk" vm_answers "$NODE_A" "$second"
    has_version "$NODE_A" "$second" 1.0.0 one
    api GET "/api/vms/$second" | jq -e '.vm.upgradeFailure.reason == "The VM didn'"'"'t start again after the upgrade."' >/dev/null \
        || die "another reason was given: $(api GET "/api/vms/$second" | jq -c .vm.upgradeFailure)"
    [ "$(in_vm "$NODE_A" "$second" "$SAME_FILES")" = "$files" ] || die "files of VM $second are not back"
    say "$(head -n 1 <<<"$files") files are the same"
}

# ssh_vm <key|password> <container> <host> <port>: logs in as root, prints what root's id prints or the refusal.
ssh_vm() {
    local how="$1" from="$2" options=(-i /tmp/lab-key -o BatchMode=yes -o PasswordAuthentication=no)
    [ "$how" = key ] || options=(-o PubkeyAuthentication=no -o NumberOfPasswordPrompts=1)
    docker exec -e SSH_ASKPASS=/tmp/lab-askpass -e SSH_ASKPASS_REQUIRE=force -e LAB_PASSWORD="$VM_PASSWORD" "$from" \
        ssh "${options[@]}" -o ConnectTimeout=8 -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null \
        -o LogLevel=ERROR -p "$4" "root@$3" "${5:-id -u}" 2>&1 || true
}
key_opens() { [ "$(ssh_vm key "$NAT" 198.51.100.21 "$(port_of "$1")")" = 0 ]; }
why_no_key() { # why_no_key <vm id> <node container it runs on>: what each side sees
    local ip port; ip="$(api GET "/api/vms/$1" | jq -r '.vm.networkConfig.privateIp')"; port="$(port_of "$1")"
    say "SSH keys: no login to VM $1, $ip, port $port"
    echo "from the internet: $(ssh_vm key "$NAT" 198.51.100.21 "$port")"
    docker exec "$NAT" cat /tmp/lab-key | docker exec -i "$2" sh -c 'umask 077; cat >/tmp/lab-key'
    echo "from its node: $(ssh_vm key "$2" "$ip" 22)"
    docker exec "$2" sh -c 'iptables -t nat -S; iptables -S FORWARD; iptables -S | grep -i decloud; virsh net-dhcp-leases default; ip neigh' || true
    in_vm "$2" "$1" 'ip -br a; ls -la /root/.ssh /etc/ssh/sshd_config.d; cut -c1-200 /root/.ssh/authorized_keys; sshd -T 2>&1 | head -5
        systemctl status ssh --no-pager 2>&1 | tail -15; cloud-init status --long; tail -20 /var/log/auth.log' || true
}
# Keys open the VM from the internet, the password doesn't. That the password is right is shown from the VM's own
# node, where the terminal and the files in the browser come from.
only_keys() { # only_keys <vm id> <node container it runs on>
    local got ip
    ( wait_for 600 "the owner's key to open VM $1 from the internet" key_opens "$1" ) || { why_no_key "$1" "$2"; exit 1; }
    # The rest of the VM's own setup must not let passwords in again.
    ssh_vm key "$NAT" 198.51.100.21 "$(port_of "$1")" 'cloud-init status --wait' >/dev/null
    ip="$(api GET "/api/vms/$1" | jq -er '.vm.networkConfig.privateIp')" || die "VM $1 has no address"
    got="$(ssh_vm password "$2" "$ip" 22)"
    [ "$got" = 0 ] || die "the password does not open VM $1 from its own node, so terminal and files would not work: $got"
    got="$(ssh_vm password "$NAT" 198.51.100.21 "$(port_of "$1")")"
    [[ "$got" == *"Permission denied (publickey)"* ]] && return
    say "SSH keys: WRONG, from the internet VM $1 answered a password with: $got"
    KEY_FAILURES="${KEY_FAILURES:-} $1"
    ssh_vm key "$NAT" 198.51.100.21 "$(port_of "$1")" 'echo "caller, as the VM sees it: $SSH_CONNECTION"; uptime
        ps -ef | grep [s]shd; ls -l --full-time /etc/ssh/sshd_config.d; tail -n +1 /etc/ssh/sshd_config.d/98* /etc/ssh/sshd_config.d/99*
        "$(command -v sshd || echo /usr/sbin/sshd)" -T -C "user=root,host=x,addr=${SSH_CONNECTION%% *}" | grep -i "^password\|^authenticationm"'
    docker exec "$2" iptables -t nat -S || true
}

# A server update meets a node whose tunnel still has the setup of before "SSH key only": the rule that gave
# every visitor the node's own address. The server renews the setup, the node rebuilds its tunnel by itself.
visitors_rule() { docker exec "$NODE_B" iptables -t nat -S POSTROUTING | grep -- '-o virbr0 '; }
tunnel_renewed() { [ "$(visitors_rule)" = '-A POSTROUTING -o virbr0 -m conntrack ! --ctstate DNAT -j MASQUERADE' ] \
    && [ "$(docker exec "$NODE_B" iptables -t mangle -S FORWARD | grep -c -- '-i virbr0 -o wg-relay .*-j DROP')" = 1 ]; }
old_tunnel_is_renewed() {
    say "SSH keys: a node that still has the tunnel setup of before"
    docker stop "$ORCH" >/dev/null
    docker exec "$MONGO" mongosh --quiet decloud_dev --eval '
        const n = db.nodes.findOne({"CgnatInfo.WireGuardConfig": /ctstate DNAT/});
        const old = n.CgnatInfo.WireGuardConfig.replaceAll("-m conntrack ! --ctstate DNAT ", "").replace(/^.* mangle .*\n/gm, "");
        db.nodes.updateOne({_id: n._id}, {$set: {"CgnatInfo.WireGuardConfig": old}});' >/dev/null || die "the stored setup could not be set back"
    docker exec "$NODE_B" sh -c 'wg-quick down wg-relay && sed -i "s/-m conntrack ! --ctstate DNAT //; / mangle /d" /etc/wireguard/wg-relay.conf \
        && wg-quick up wg-relay' >/dev/null 2>&1 || die "node B's tunnel could not be set back"
    [ "$(visitors_rule)" = '-A POSTROUTING -o virbr0 -j MASQUERADE' ] || die "node B does not have the old rule: $(visitors_rule)"
    docker start "$ORCH" >/dev/null
    wait_for 300 "node B to have the new rule, and only that" tunnel_renewed
    wait_for 300 "node B's tunnel to handshake again" handshake "$NODE_B" wg-relay
    wait_for 300 "the orchestrator to reach node B again" agent_answers "$TIP"
    wait_for 600 "node B to be ready again" ready lab-node-b
}

# "SSH key only" holds on every system we offer, on a public node and behind a relay, after a restart and a move.
recipe_ssh_keys() {
    say "SSH keys: a customer with a key"
    new_tenant
    local c image images vm node boot
    docker exec "$NAT" sh -c 'rm -f /tmp/lab-key*; ssh-keygen -q -t ed25519 -N "" -f /tmp/lab-key'
    for c in "$NAT" "$NODE_A" "$NODE_B"; do
        docker exec "$c" sh -c 'printf "#!/bin/sh\necho \"\$LAB_PASSWORD\"\n" >/tmp/lab-askpass && chmod 755 /tmp/lab-askpass'
    done
    api POST /api/user/me/ssh-keys "$(jq -n --arg k "$(docker exec "$NAT" cat /tmp/lab-key.pub)" '{name:"lab", publicKey:$k}')" >/dev/null \
        || die "the key was not saved"

    old_tunnel_is_renewed

    images="$(curl -fsS "$ORCH_URL/api/system/images" | jq -r '.data[] | .id + "|" + .byArchitecture.amd64.url')"
    [ -n "$images" ] || die "the orchestrator offers no system"
    # The default system first: it goes through the most.
    for image in $(grep '^ubuntu-22.04|' <<<"$images"; grep -v '^ubuntu-22.04|' <<<"$images"); do
        # Nobody gets a VM from an image that is gone, so it says nothing about SSH.
        curl -fsSIL -m 60 -o /dev/null "${image#*|}" || { say "SSH keys: NOT TESTED, no image to download for ${image%%|*}"; continue; }
        image="${image%%|*}"
        # The default system on the public node too; every system behind the relay.
        for node in "$B_ID" $([ "$image" != ubuntu-22.04 ] || echo "$A_ID"); do
            c="$NODE_B"; [ "$node" = "$B_ID" ] || c="$NODE_A"
            say "SSH keys: $image on $c"
            sign_in
            vm="$(api POST /api/vms "$(jq -n --arg n "$node" --arg i "$image" '{name:"lab-keys", nodeId:$n, spec:{virtualCpuCores:1,
                memoryBytes:1073741824, diskBytes:10737418240, replicationFactor:0, imageId:$i, sshKeyOnly:true}}')")" || die "no VM with $image"
            VM_PASSWORD="$(jq -er .password <<<"$vm")" || die "the VM came without a password"
            vm="$(jq -r .vmId <<<"$vm")"
            wait_for 1500 "VM $vm to run" vm_is "$vm" 3
            wait_for 600 "the orchestrator to know the VM's address" vm_has_address "$vm"
            api POST "/api/vms/$vm/direct-access/ports" '{"vmPort":22,"label":"ssh"}' >/dev/null || die "no port was opened"
            only_keys "$vm" "$c"
            if [ "$image" = ubuntu-22.04 ] && [ "$c" = "$NODE_B" ]; then
                say "SSH keys: still so after a restart"
                wait_for 300 "VM $vm to answer its node" vm_answers "$c" "$vm"
                boot="$(boot_id "$c" "$vm")"
                api POST "/api/vms/$vm/action" '{"action":2}' >/dev/null || die "the restart was refused"
                wait_for 300 "VM $vm to boot again" booted_again "$c" "$vm" "$boot"
                only_keys "$vm" "$c"
                say "SSH keys: still so after a move to node A"
                sign_in; migrate "$vm" "$A_ID" false
                wait_for 2400 "VM $vm to run on node A" runs_on "$vm" "$A_ID"
                wait_for 600 "the orchestrator to know the VM's new address" vm_has_address "$vm"
                only_keys "$vm" "$NODE_A"
            fi
            sign_in; delete_vm "$vm"
        done
    done
    [ -z "${KEY_FAILURES:-}" ] || die "these VMs took a password from the internet:$KEY_FAILURES"
}

# With DeCloud.Builds next to this repository, the nodes' block stores run the program from its
# source instead of the released one, so that a change can be tested before it is released. The
# nodes find it in their cache under its hash, which the template in the database now names.
# --- One VM that uses the disk without a break.
disk_limit() { # disk_limit <node container> <vm id> [--config]: "<bytes per second> <operations per second>", 0 = none
    docker exec "$1" virsh blkdeviotune "$2" vda ${3:-} \
        | awk '$1 ~ /^total_bytes_sec:?$/ {b=$NF} $1 ~ /^total_iops_sec:?$/ {i=$NF} END {print b+0, i+0}'
}
limit_is() { [ "$(disk_limit "$1" "$2")" = "$3" ]; }
written() { docker exec "$1" virsh domblkstat "$2" vda | awk '$2 == "wr_bytes" {print $3}'; }
unsaved_more_than() { in_vm "$1" "$2" "awk -v least=$3 '\$1 == \"Dirty:\" {exit !(\$2 > least)}' /proc/meminfo"; } # unsaved_more_than <node container> <vm id> <KB>
save_time() { # save_time <node container> <vm id>: ms for a small save that must be on the disk (of 300, one after another)
    in_vm "$1" "$2" 's=$(date +%s%N); dd if=/dev/zero of=/root/small bs=4k count=300 oflag=dsync 2>/dev/null; echo $(( ($(date +%s%N) - s) / 300000000 ))'
}

recipe_busy_disk() {
    say "Busy disk: every customer's VM has a limit, a system VM has none"
    local relay limit greedy neighbour bytes operations before after rate quiet busy
    relay="$(relay_vm)"
    limit="$(disk_limit "$NODE_A" "$relay")"
    [ "$limit" = "0 0" ] || die "node A's relay VM has a disk limit: $limit"
    new_tenant
    customer_vm lab-neighbour 0; neighbour="$VM"
    customer_vm lab-greedy 1; greedy="$VM"
    limit="$(disk_limit "$NODE_B" "$greedy")"; read -r bytes operations <<<"$limit"
    [ "$bytes" -ge 20971520 ] && [ "$operations" -ge 500 ] || die "VM $greedy has no disk limit: $limit"
    say "Busy disk: node B measured $(docker exec "$NODE_B" cat /var/lib/decloud/vms/disk-speed.json); each VM may use $limit"
    wait_for 900 "VM $neighbour to finish its first boot" vm_settled "$NODE_B" "$neighbour"
    wait_for 900 "VM $greedy to finish its first boot" vm_settled "$NODE_B" "$greedy"
    quiet="$(save_time "$NODE_B" "$neighbour")" || die "saving in VM $neighbour failed"

    # It may keep 80% of its memory unsaved, far more than a VM usually does.
    say "Busy disk: one VM writes without a break; it stays within its limit, and its neighbour can save"
    in_vm "$NODE_B" "$greedy" 'cd /proc/sys/vm && echo 80 >dirty_ratio && echo 70 >dirty_background_ratio
        setsid sh -c "while :; do dd if=/dev/zero of=/root/greedy bs=1M count=3000 conv=notrunc; done" >/dev/null 2>&1 </dev/null &' \
        || die "VM $greedy doesn't write"
    sleep 60
    before="$(written "$NODE_B" "$greedy")"; sleep 30; after="$(written "$NODE_B" "$greedy")"
    rate=$(( (after - before) / 30 ))
    [ "$rate" -gt $((bytes / 3)) ] || die "VM $greedy wrote only $rate bytes per second, so this check shows nothing"
    [ "$rate" -lt $((bytes * 5 / 4)) ] || die "VM $greedy wrote $rate bytes per second; its limit is $bytes"
    busy="$(save_time "$NODE_B" "$neighbour")" || die "saving in VM $neighbour failed next to a busy VM"
    say "Busy disk: $rate bytes per second; a save next door took $quiet ms before and $busy ms now"
    [ "$busy" -le 50 ] || die "a save next to a busy VM takes $busy ms"

    # For a copy the VM must be still for a moment, with everything it has in memory on the disk.
    # Its node waits 30 seconds for that; with this limit it would need more.
    say "Busy disk: the busy VM is copied, also with more unsaved data than its limit lets out in time"
    local slow="6291456 500" version log
    docker exec "$NODE_B" virsh blkdeviotune "$greedy" vda --total-bytes-sec 6291456 --total-iops-sec 500 --live --config >/dev/null
    # Such a VM answers its node slowly, so a question can go unanswered.
    wait_for 300 "VM $greedy to have that much unsaved data" unsaved_more_than "$NODE_B" "$greedy" $((6291456 * 45 / 1024))
    wait_for 1200 "the first version of the copy" manifest_exists "$greedy"
    log="$(docker exec "$NODE_B" sh -c 'wc -l </var/log/decloud/agent.log')"
    version="$(( $(manifest "$greedy" m.Version) + 2 ))"
    wait_for 3600 "a full copy of version $version or later" confirmed_from "$greedy" "$version"
    log="$(docker exec "$NODE_B" tail -n "+$((log + 1))" /var/log/decloud/agent.log | grep "$greedy")" || true
    grep -q 'snapshot taken' <<<"$log" || die "no round of VM $greedy was seen in node B's log"
    if grep -E 'fsfreeze failed|fsthaw failed|guest agent unresponsive|disk limit back' <<<"$log"; then die "VM $greedy was not still for its copy"; fi
    wait_for 120 "VM $greedy to have its limit again" limit_is "$NODE_B" "$greedy" "$slow"

    say "Busy disk: a VM that lost its limit has it again once its node evaluates, and the node tells that its disk was busy"
    docker exec "$NODE_B" virsh blkdeviotune "$greedy" vda --total-bytes-sec 0 --total-iops-sec 0 --live --config >/dev/null
    on_node "$NODE_B" -fsS -X POST -H 'Content-Type: application/json' -d '{}' http://localhost/api/orchestrator/evaluate \
        | jq -ec '.diskSpeed | ., .wasBusy' || die "node B did not measure its disk, or took a busy disk for a quiet one"
    read -r bytes operations <<<"$(disk_limit "$NODE_B" "$greedy")"
    [ "$bytes" -ge 20971520 ] && [ "$operations" -ge 500 ] || die "VM $greedy has no disk limit after the evaluation"
    delete_vm "$greedy"
    delete_vm "$neighbour"
}

templates_seeded() { docker logs "$ORCH" 2>&1 | grep -c 'System VM templates seeded' >/dev/null; }
own_store_program() {
    local source="$ROOT/DeCloud.Builds/system-vms/blockstore/src" hash
    [ -d "$source" ] || { say "Block stores: the released program"; return 0; }
    say "Block stores: the program from DeCloud.Builds $(git -C "$source" rev-parse --short HEAD)"
    (cd "$source" && CGO_ENABLED=0 GOOS=linux GOARCH=amd64 go build -trimpath -ldflags="-s -w -X main.Version=lab" -o "$RUN_DIR/store-program" .) \
        || die "the block store's program was not built"
    hash="$(sha256sum "$RUN_DIR/store-program" | cut -d' ' -f1)"
    STORE_PROGRAM="$RUN_DIR/$hash"; mv "$RUN_DIR/store-program" "$STORE_PROGRAM"; chmod 644 "$STORE_PROGRAM"
    # A start of the orchestrator puts the released one back into the database; so after that.
    wait_for 120 "the orchestrator to write its templates" templates_seeded
    docker exec "$MONGO" mongosh --quiet decloud_dev --eval "
        const done = db.vmTemplates.updateOne({Slug: 'system-blockstore'},
            {\$set: {'Artifacts.\$[a].Sha256': '$hash', 'Artifacts.\$[a].SizeBytes': Long('$(stat -c %s "$STORE_PROGRAM")')}, \$inc: {Revision: 1}},
            {arrayFilters: [{'a.Name': 'blockstore-node', 'a.Architecture': 'amd64'}]});
        if (done.modifiedCount !== 1) quit(1);" >/dev/null || die "the template of the block store was not changed"
}

cmd_up() {
    local recipe="${1:-}"
    [ -n "$recipe" ] && [[ " ${RECIPES[*]} " == *" $recipe "* ]] || die "name one recipe: ${RECIPES[*]}"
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
    lab_compose up -d --build --wait --no-deps caddy orchestrator
    docker exec "$ORCH" /lab/orchestrator-wg.sh

    own_store_program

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

    say "Start: node A runs the relay and becomes ready"
    wait_for 3000 "lab-node-a to become ready (relay, DHT and BlockStore VMs)" ready lab-node-a
    wait_for 600 "the relay to take in node A's own system VMs" \
        docker exec "$NODE_A" grep -q 'WG mesh enrollment proxied successfully' /var/log/decloud/agent.log

    say "Start: node B, behind the NAT box, gets a relay and tunnels to it"
    wait_for 900 "node B's wg-relay tunnel to handshake with node A" handshake "$NODE_B" wg-relay
    say "Start: the orchestrator reaches node B's agent through the tunnel"
    wait_for 300 "the orchestrator's tunnel to handshake with the relay" handshake "$ORCH" wg-relay-client
    TIP="$(tunnel_ip_b)"
    [ -n "$TIP" ] || die "node B has no wg-relay address"
    wait_for 120 "the orchestrator to reach node B at $TIP:5443" agent_answers "$TIP"
    say "Start: node B becomes ready (its system VMs, over the tunnel)"
    wait_for 3000 "lab-node-b to become ready" ready lab-node-b

    A_ID="$(node_id lab-node-a)"; B_ID="$(node_id lab-node-b)"
    "recipe_${recipe//-/_}"
    say "GO: $recipe"
}

case "${1:-}" in
    up) cmd_up "${2:-}" ;;
    logs) cmd_logs ;;
    down) cmd_down ;;
    *) die "usage: dev/lab/lab.sh [up <recipe>|logs|down]" ;;
esac
