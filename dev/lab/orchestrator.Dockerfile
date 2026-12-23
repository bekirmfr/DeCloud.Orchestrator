# syntax=docker/dockerfile:1
# ============================================
# Lab orchestrator (TEST ONLY): the dev stack's orchestrator plus WireGuard
#
# In the network lab the orchestrator reaches nodes behind CGNAT through
# its wg-relay-client tunnel, as on the real server (install.sh
# --enable-wireguard). This adds the tools for it; the code is unchanged.
# Built by dev/lab/lab.sh on top of decloud-orchestrator:dev.
# ============================================
FROM decloud-orchestrator:dev
# Root, as on the real server (install.sh runs the service as root): the
# orchestrator calls wg and wg-quick itself to add relay peers.
USER root
RUN apt-get update && apt-get install -y --no-install-recommends wireguard-tools iproute2 \
    && rm -rf /var/lib/apt/lists/*
COPY orchestrator-wg.sh /lab/orchestrator-wg.sh
