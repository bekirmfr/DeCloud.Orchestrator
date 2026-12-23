#!/usr/bin/env bash
# The orchestrator's tunnel interface, as install.sh's configure_wireguard_interface
# sets it up on the real server: wg-relay-client, 10.20.0.1/24, a fresh keypair,
# no peers (the orchestrator adds each relay when it registers).
set -euo pipefail
mkdir -p /etc/wireguard && chmod 700 /etc/wireguard
umask 077
wg genkey > /etc/wireguard/orchestrator-private.key
wg pubkey < /etc/wireguard/orchestrator-private.key > /etc/wireguard/orchestrator-public.key
chmod 644 /etc/wireguard/orchestrator-public.key
cat > /etc/wireguard/wg-relay-client.conf <<CONF
[Interface]
Address = 10.20.0.1/24
PrivateKey = $(cat /etc/wireguard/orchestrator-private.key)
ListenPort = 51821
PostUp = ip route add 10.20.0.0/16 dev wg-relay-client 2>/dev/null || true
PreDown = ip route del 10.20.0.0/16 dev wg-relay-client 2>/dev/null || true
CONF
wg-quick up wg-relay-client
