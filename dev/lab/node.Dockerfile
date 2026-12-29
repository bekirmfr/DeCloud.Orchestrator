# syntax=docker/dockerfile:1
# ============================================
# Lab node (TEST ONLY): the real NodeAgent with real libvirt and KVM
#
# Unlike the simulated node, nothing is faked: the agent creates real VMs
# with libvirt. It runs as a privileged container with /dev/kvm and systemd
# as PID 1, because the agent and libvirt expect a systemd machine. Used by
# dev/lab/lab.sh on a machine (or CI runner) that has /dev/kvm.
#
# The image holds no keys: the operator key, machine id, SSH CA and the
# signed node declaration are created fresh by lab.sh on every run.
#
# Build from the NodeAgent repo root, with Shared as a named context:
#   docker build -f ../DeCloud.Orchestrator/dev/lab/node.Dockerfile \
#     --build-context shared=../Decloud.Shared \
#     --build-context lab=../DeCloud.Orchestrator/dev/lab -t decloud-labnode:dev .
# ============================================

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /src
COPY --from=shared . Decloud.Shared/
RUN rm -rf Decloud.Shared/bin Decloud.Shared/obj Decloud.Shared/.git
COPY src/ DeCloud.NodeAgent/src/
RUN dotnet publish DeCloud.NodeAgent/src/DeCloud.NodeAgent/DeCloud.NodeAgent.csproj \
      -c Release -o /publish --no-self-contained

FROM ubuntu:24.04
ENV DEBIAN_FRONTEND=noninteractive container=docker
# The packages install.sh installs on a real node (install_libvirt,
# install_wireguard, base dependencies), plus systemd to run them. With
# --no-install-recommends, qemu needs its spice modules named (the qxl video
# card the agent asks for). udhcpc is for a check of the lab. No resolvconf: a node must not need it for its tunnel.
RUN apt-get update && apt-get install -y --no-install-recommends \
      systemd systemd-sysv dbus ca-certificates curl wget jq iproute2 iptables ebtables udhcpc \
      qemu-kvm qemu-system-modules-spice libvirt-daemon-system libvirt-clients bridge-utils virtinst \
      cloud-image-utils genisoimage qemu-utils libguestfs-tools openssh-client \
      openssh-server sysbench wireguard-tools conntrack dnsmasq-base \
      aspnetcore-runtime-8.0 libicu74 \
    && rm -rf /var/lib/apt/lists/* \
    && rm -f /etc/machine-id /var/lib/dbus/machine-id \
    # Installed without a running systemd, the package enables every libvirtd
    # socket, including TLS and TCP, and libvirtd then refuses to start
    # without TLS certificates. A real node has neither socket on.
    && systemctl mask libvirtd-tls.socket libvirtd-tcp.socket

COPY --from=build /publish /opt/decloud/publish
# The files install.sh writes (create_configuration, create_systemd_service),
# for a node whose orchestrator is the lab's (198.51.100.10:5000).
COPY --from=lab decloud-node-agent.service /etc/systemd/system/
COPY --from=lab node-appsettings.json /opt/decloud/publish/appsettings.Production.json
# The relay NAT helper install_relay_nat_support copies in: the agent calls it
# to forward the relay VM's WireGuard port (UDP 51820) from the node's address.
COPY --chmod=755 decloud-relay-nat /usr/local/bin/decloud-relay-nat
# Where install.sh keeps itself on a real node (for 'decloud update'). The lab loads
# single steps from it.
COPY install.sh /usr/local/share/decloud/install.sh
RUN mkdir -p /etc/decloud /var/lib/decloud/vms /var/log/decloud

STOPSIGNAL SIGRTMIN+3
CMD ["/sbin/init"]
