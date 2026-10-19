#!/usr/bin/env bash
set -euo pipefail

if [[ ${EUID} -ne 0 ]]; then
    echo "configure-server.sh must run as root" >&2
    exit 1
fi

if [[ $(uname -m) != "aarch64" ]]; then
    echo "unsupported server architecture: $(uname -m)" >&2
    exit 1
fi

for executable in /opt/file-transfer/server-transfer-server /opt/file-transfer/server-transfer-admin; do
    if [[ ! -x ${executable} ]]; then
        echo "missing executable: ${executable}" >&2
        exit 1
    fi
done

if ! getent group file-transfer >/dev/null; then
    groupadd --system file-transfer
fi

if ! getent passwd file-transfer >/dev/null; then
    useradd --system --gid file-transfer --home-dir /var/lib/file-transfer --shell /usr/sbin/nologin file-transfer
fi

usermod --append --groups file-transfer ubuntu

install -d -o root -g root -m 0755 /opt/file-transfer
install -d -o file-transfer -g file-transfer -m 2770 /var/lib/file-transfer
install -d -o root -g file-transfer -m 0750 /srv/file-transfer
install -d -o file-transfer -g file-transfer -m 0770 /srv/file-transfer/data
install -d -o root -g file-transfer -m 0750 /etc/file-transfer

# The SSH management program can create the database as the ubuntu user before
# the service first starts. Normalize existing SQLite files so the restricted
# service account can migrate and use them.
find /var/lib/file-transfer -maxdepth 1 -type f -name 'state.db*' \
    -exec chown file-transfer:file-transfer {} + \
    -exec chmod 0660 {} +

if [[ ! -s /etc/file-transfer/server.key || ! -s /etc/file-transfer/server.crt ]]; then
    temporary_directory=$(mktemp -d)
    trap 'rm -rf -- "${temporary_directory}"' EXIT
    openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "${temporary_directory}/server.key"
    openssl req -new -x509 -sha256 -days 3650 \
        -key "${temporary_directory}/server.key" \
        -out "${temporary_directory}/server.crt" \
        -subj "/CN=file.987168.xyz" \
        -addext "subjectAltName=DNS:file.987168.xyz,IP:92.5.64.232" \
        -addext "basicConstraints=critical,CA:FALSE" \
        -addext "keyUsage=critical,digitalSignature" \
        -addext "extendedKeyUsage=serverAuth"
    install -o root -g file-transfer -m 0640 "${temporary_directory}/server.key" /etc/file-transfer/server.key
    install -o root -g root -m 0644 "${temporary_directory}/server.crt" /etc/file-transfer/server.crt
fi

cat > /etc/systemd/system/file-transfer-firewall.service <<'UNIT'
[Unit]
Description=Private file transfer connection limits
Before=file-transfer.service

[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/usr/sbin/iptables -I INPUT 1 -p tcp --syn --dport 8443 -m connlimit --connlimit-above 12 --connlimit-mask 32 -j DROP
ExecStart=/usr/sbin/iptables -I INPUT 1 -p tcp --syn --dport 8443 -m hashlimit --hashlimit-above 60/minute --hashlimit-burst 30 --hashlimit-mode srcip --hashlimit-name ft8443 -j DROP
ExecStop=-/usr/sbin/iptables -D INPUT -p tcp --syn --dport 8443 -m hashlimit --hashlimit-above 60/minute --hashlimit-burst 30 --hashlimit-mode srcip --hashlimit-name ft8443 -j DROP
ExecStop=-/usr/sbin/iptables -D INPUT -p tcp --syn --dport 8443 -m connlimit --connlimit-above 12 --connlimit-mask 32 -j DROP

[Install]
WantedBy=multi-user.target
UNIT

cat > /etc/systemd/system/file-transfer.service <<'UNIT'
[Unit]
Description=Private file transfer server
Wants=network-online.target
Requires=file-transfer-firewall.service
After=network-online.target file-transfer-firewall.service

[Service]
Type=simple
User=file-transfer
Group=file-transfer
WorkingDirectory=/opt/file-transfer
ExecStart=/opt/file-transfer/server-transfer-server
Restart=on-failure
RestartSec=5s
UMask=0007
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=ASPNETCORE_URLS=https://0.0.0.0:8443
Environment=FileTransfer__StateDatabase=/var/lib/file-transfer/state.db
Environment=FileTransfer__DataDirectory=/srv/file-transfer/data
Environment=Kestrel__Certificates__Default__Path=/etc/file-transfer/server.crt
Environment=Kestrel__Certificates__Default__KeyPath=/etc/file-transfer/server.key
Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/file-transfer/.net
NoNewPrivileges=true
PrivateTmp=true
PrivateDevices=true
ProtectSystem=strict
ProtectHome=true
ProtectKernelTunables=true
ProtectKernelModules=true
ProtectControlGroups=true
ProtectHostname=true
ProtectClock=true
RestrictSUIDSGID=true
RestrictRealtime=true
LockPersonality=true
CapabilityBoundingSet=
AmbientCapabilities=
RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6
ReadWritePaths=/var/lib/file-transfer /srv/file-transfer/data

[Install]
WantedBy=multi-user.target
UNIT

chmod 0644 /etc/systemd/system/file-transfer.service /etc/systemd/system/file-transfer-firewall.service
systemctl daemon-reload
systemd-analyze verify /etc/systemd/system/file-transfer.service /etc/systemd/system/file-transfer-firewall.service

if command -v ufw >/dev/null 2>&1 && ufw status | grep -q '^Status: active'; then
    ufw allow 8443/tcp comment 'file-transfer HTTPS'
elif iptables -S INPUT | grep -qx -- '-P INPUT ACCEPT'; then
    echo "host firewall INPUT policy already permits TCP 8443"
else
    echo "host firewall policy is not managed by UFW and does not permit TCP 8443" >&2
    exit 1
fi
