#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C

fail() {
    echo "$*" >&2
    exit 1
}

[[ $EUID -eq 0 && -n "${SUDO_USER:-}" && "$SUDO_USER" != root ]] || fail '请用普通管理员账号通过 sudo 运行'
(( $# == 3 || $# == 4 )) || fail '请通过 Windows FT 服务器助手启动'
action=$1
ip=$2
port=$3
domain=${4:-}
[[ $port =~ ^[1-9][0-9]{3,4}$ ]] && (( port >= 1024 && port <= 65535 )) || fail 'FT 端口无效'
[[ -d /run/systemd/system ]] || fail '需要使用 systemd 的服务器'
exec 9>/run/ft-deployment.lock
flock -n 9 || fail '另一项 FT 维护操作正在进行'
base=/opt/file-transfer
database=/var/lib/file-transfer/state.db
service=file-transfer.service
firewall=file-transfer-firewall.service
programs=(server-transfer-server server-transfer-admin)

check_health() {
    local response
    for attempt in {1..20}; do
        if response=$(curl -q -kfs --max-time 3 "https://127.0.0.1:$port/health/live") && [[ $response == '{"status":"live"}' ]]; then
            echo '本机 HTTPS 检查通过'
            return
        fi
        sleep 1
    done
    journalctl -u "$service" -u "$firewall" -n 20 --no-pager
    fail '本机服务未就绪，请先检查服务日志'
}

backup_server() {
    [[ -s $database && -s /etc/file-transfer/server.key && -s /etc/file-transfer/server.crt ]] || fail '未找到完整的 FT 数据库和证书'
    systemctl is-active --quiet "$service" || fail '请确认现有服务正在运行'
    install -d -o root -g root -m 0700 /var/backups/ft
    local backup="/var/backups/ft/ft-$(date -u +%Y%m%dT%H%M%SZ).tar.gz"
    local items=(opt/file-transfer etc/file-transfer var/lib/file-transfer srv/file-transfer/data
        etc/systemd/system/file-transfer.service etc/systemd/system/file-transfer-firewall.service)
    local bytes free
    bytes=$(cd / && du -sb --total "${items[@]}" | tail -1 | cut -f1)
    free=$(df -B1 --output=avail /var/backups/ft | tail -1)
    (( free > bytes + bytes / 50 + 1073741824 )) || fail '备份分区可用空间不足'
    [[ ! -e $backup ]] || fail '同名备份已存在'
    echo '正在暂停 FT 并备份，请等待完成 ...'
    trap 'rm -f -- "$backup.partial"; systemctl start "$service"' EXIT
    systemctl stop "$service"
    (umask 077; tar -C / -czf "$backup.partial" --exclude='var/lib/file-transfer/.net' "${items[@]}")
    tar -tzf "$backup.partial" >/dev/null
    mv "$backup.partial" "$backup"
    echo '备份 SHA-256 和路径'
    sha256sum "$backup"
}

case "$action" in
    install)
        for path in "$base" /var/lib/file-transfer /etc/file-transfer /srv/file-transfer /etc/systemd/system/"$service" /etc/systemd/system/"$firewall"; do
            [[ ! -e $path && ! -L $path ]] || fail "发现已有路径 $path ，已停止首次安装。请使用检查模式或先核实原部署。"
        done
        if getent group file-transfer >/dev/null || getent passwd file-transfer >/dev/null; then
            fail '已有 file-transfer 账号或组，请先核对原部署'
        fi
        . /etc/os-release
        case "$ID:$VERSION_ID" in
            ubuntu:24.04) libs=(libicu74 libssl3t64) ;;
            ubuntu:22.04) libs=(libicu70 libssl3) ;;
            debian:12) libs=(libicu72 libssl3) ;;
            *) fail '自动安装支持 Ubuntu 24.04、22.04 和 Debian 12' ;;
        esac
        df -h / /srv /var/lib
        free=$(df -B1 --output=avail / | tail -1)
        (( free > 20 * 1024 ** 3 )) || fail '根分区空闲空间必须大于 20 GiB'
        if (( free < 45 * 1024 ** 3 )); then echo '提示：根分区不足 45 GiB 空闲，大文件传输可能失败'; fi
        apt-get update
        DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
            ca-certificates curl openssl iptables iproute2 libgcc-s1 libstdc++6 libc6 libgssapi-krb5-2 zlib1g tzdata "${libs[@]}"
        listeners=$(ss -H -lnt "sport = :$port")
        [[ -z $listeners ]] || fail "TCP $port 已被占用"
        if ! (command -v ufw >/dev/null && ufw status | grep -q '^Status: active') &&
           ! iptables -S INPUT | grep -qx -- '-P INPUT ACCEPT'; then
            fail '本机防火墙使用自定义默认拒绝策略，自动安装已停止。请由管理员核对配置，不要清空规则。'
        fi
        install -d -o root -g root -m 0755 "$base"
        install -o root -g root -m 0755 "${programs[@]}" "$base/"
        FILE_TRANSFER_IP="$ip" FILE_TRANSFER_DOMAIN="$domain" FILE_TRANSFER_PORT="$port" \
            FILE_TRANSFER_ADMIN_USER="$SUDO_USER" bash ./configure-server.sh
        [[ ! -e $database ]] || fail '发现已有数据库，拒绝覆盖'
        runuser -u file-transfer -- touch "$database"
        chmod 0660 "$database"
        systemctl enable --now "$firewall" "$service"
        ;;
    backup|upgrade)
        if [[ $action == upgrade ]]; then
            grep -Fxq "Environment=ASPNETCORE_URLS=https://0.0.0.0:$port" "/etc/systemd/system/$service" || fail 'FT 端口与现有服务不一致'
        fi
        backup_server
        if [[ $action == upgrade ]]; then
            install -o root -g root -m 0755 "${programs[@]}" "$base/"
        fi
        systemctl start "$service"
        trap - EXIT
        if [[ $action == backup ]]; then
            systemctl is-active --quiet "$service"
            echo '备份完成，已重新启动服务'
            exit 0
        fi
        ;;
    *) fail '未知操作' ;;
esac
check_health
