#!/usr/bin/env bash
set -euo pipefail

if [[ ${EUID} -ne 0 ]]; then
    echo "configure-server.sh must run as root" >&2
    exit 1
fi

ARCH="$(uname -m)"
case "${ARCH}" in
    aarch64|x86_64) ;;
    *)
        echo "unsupported server architecture: ${ARCH}" >&2
        exit 1
        ;;
esac

SERVER_DOMAIN="${FILE_TRANSFER_DOMAIN:-${SERVER_DOMAIN:-}}"
SERVER_IP="${FILE_TRANSFER_IP:-${SERVER_IP:-}}"
SERVER_PORT="${FILE_TRANSFER_PORT:-${SERVER_PORT:-8443}}"
ADMIN_USER="${FILE_TRANSFER_ADMIN_USER:-${ADMIN_USER:-${SUDO_USER:-}}}"

if [[ ! "${SERVER_PORT}" =~ ^[0-9]+$ ]] || (( SERVER_PORT < 1 || SERVER_PORT > 65535 )); then
    echo "invalid SERVER_PORT: ${SERVER_PORT}" >&2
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

if [[ -n "${ADMIN_USER}" ]]; then
    if ! id -u "${ADMIN_USER}" >/dev/null 2>&1; then
        echo "admin user does not exist: ${ADMIN_USER}" >&2
        exit 1
    fi
    usermod --append --groups file-transfer "${ADMIN_USER}"
else
    echo "notice: ADMIN_USER not specified; skipped adding SSH user to file-transfer group" >&2
fi

install -d -o root -g root -m 0755 /opt/file-transfer
install -d -o file-transfer -g file-transfer -m 2770 /var/lib/file-transfer
install -d -o root -g file-transfer -m 0750 /srv/file-transfer
install -d -o file-transfer -g file-transfer -m 0770 /srv/file-transfer/data
install -d -o root -g file-transfer -m 0750 /etc/file-transfer

find /var/lib/file-transfer -maxdepth 1 -type f -name 'state.db*' \
    -exec chown file-transfer:file-transfer {} + \
    -exec chmod 0660 {} +

if [[ ! -s /etc/file-transfer/server.key || ! -s /etc/file-transfer/server.crt ]]; then
    if [[ -z "${SERVER_DOMAIN}" && -z "${SERVER_IP}" ]]; then
        echo "missing TLS certificate and neither SERVER_DOMAIN nor SERVER_IP was provided" >&2
        echo "usage: sudo SERVER_DOMAIN=file.example.com SERVER_IP=1.2.3.4 ADMIN_USER=ubuntu ./configure-server.sh" >&2
        exit 1
    fi

    CERT_CN="${SERVER_DOMAIN:-${SERVER_IP}}"
    SAN_ENTRIES=""
    if [[ -n "${SERVER_DOMAIN}" ]]; then
        SAN_ENTRIES="DNS:${SERVER_DOMAIN}"
    fi
    if [[ -n "${SERVER_IP}" ]]; then
        if [[ -n "${SAN_ENTRIES}" ]]; then
            SAN_ENTRIES="${SAN_ENTRIES},IP:${SERVER_IP}"
        else
            SAN_ENTRIES="IP:${SERVER_IP}"
        fi
    fi

    temporary_directory=$(mktemp -d)
    trap 'rm -rf -- "${temporary_directory}"' EXIT
    openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "${temporary_directory}/server.key"
    openssl req -new -x509 -sha256 -days 3650 \
        -key "${temporary_directory}/server.key" \
        -out "${temporary_directory}/server.crt" \
        -subj "/CN=${CERT_CN}" \
        -addext "subjectAltName=${SAN_ENTRIES}" \
        -addext "basicConstraints=critical,CA:FALSE" \
        -addext "keyUsage=critical,digitalSignature" \
        -addext "extendedKeyUsage=serverAuth"
    install -o root -g file-transfer -m 0640 "${temporary_directory}/server.key" /etc/file-transfer/server.key
    install -o root -g root -m 0644 "${temporary_directory}/server.crt" /etc/file-transfer/server.crt
fi

SPKI_PIN=$(openssl x509 -in /etc/file-transfer/server.crt -pubkey -noout \
    | openssl pkey -pubin -outform DER \
    | openssl dgst -sha256 -binary \
    | openssl base64)
echo "server arch: ${ARCH}"
echo "server port: ${SERVER_PORT}"
echo "SPKI SHA-256 (Base64): ${SPKI_PIN}"

cat > /etc/systemd/system/file-transfer-firewall.service <<UNIT
[Unit]
Description=Private file transfer connection limits
After=ufw.service netfilter-persistent.service
Before=file-transfer.service

[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/bin/sh -c '/usr/sbin/iptables -C INPUT -p tcp --syn --dport ${SERVER_PORT} -m connlimit --connlimit-above 12 --connlimit-mask 32 -j DROP 2>/dev/null || /usr/sbin/iptables -I INPUT 1 -p tcp --syn --dport ${SERVER_PORT} -m connlimit --connlimit-above 12 --connlimit-mask 32 -j DROP'
ExecStart=/bin/sh -c '/usr/sbin/iptables -C INPUT -p tcp --syn --dport ${SERVER_PORT} -m hashlimit --hashlimit-above 60/minute --hashlimit-burst 30 --hashlimit-mode srcip --hashlimit-name ft${SERVER_PORT} -j DROP 2>/dev/null || /usr/sbin/iptables -I INPUT 1 -p tcp --syn --dport ${SERVER_PORT} -m hashlimit --hashlimit-above 60/minute --hashlimit-burst 30 --hashlimit-mode srcip --hashlimit-name ft${SERVER_PORT} -j DROP'
ExecStop=-/usr/sbin/iptables -D INPUT -p tcp --syn --dport ${SERVER_PORT} -m hashlimit --hashlimit-above 60/minute --hashlimit-burst 30 --hashlimit-mode srcip --hashlimit-name ft${SERVER_PORT} -j DROP
ExecStop=-/usr/sbin/iptables -D INPUT -p tcp --syn --dport ${SERVER_PORT} -m connlimit --connlimit-above 12 --connlimit-mask 32 -j DROP

[Install]
WantedBy=multi-user.target
UNIT

cat > /etc/systemd/system/file-transfer.service <<UNIT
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
Environment=ASPNETCORE_URLS=https://0.0.0.0:${SERVER_PORT}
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
    ufw allow "${SERVER_PORT}/tcp" comment 'file-transfer HTTPS'
elif iptables -S INPUT | grep -qx -- '-P INPUT ACCEPT'; then
    echo "host firewall INPUT policy already permits TCP ${SERVER_PORT}"
else
    echo "host firewall policy is not managed by UFW and does not permit TCP ${SERVER_PORT}" >&2
    exit 1
fi
