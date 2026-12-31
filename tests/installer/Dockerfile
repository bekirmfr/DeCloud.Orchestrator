# A Caddy from before Cloudflare's newer tokens, which start with cfut_.
FROM caddy:2.11.9-builder AS caddy
RUN xcaddy build --with github.com/caddy-dns/cloudflare@v0.2.3

# A server to install the Orchestrator on: Ubuntu with systemd. The packages are here only
# to make the test quick; install.sh installs what is missing.
FROM ubuntu:24.04
RUN apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends \
        systemd systemd-sysv dbus aspnetcore-runtime-8.0 bsdextrautils ca-certificates curl fail2ban gnupg \
        iproute2 iptables jq openssl procps python3 ufw wireguard-tools \
    && rm -rf /var/lib/apt/lists/*
# The Node.js version of the live server. The one in Ubuntu 24.04 is too old.
COPY --from=node:20-slim /usr/local/bin/node /usr/local/bin/node
COPY --from=caddy /usr/bin/caddy /usr/local/bin/caddy
COPY cosign /usr/local/bin/cosign
CMD ["/sbin/init"]
