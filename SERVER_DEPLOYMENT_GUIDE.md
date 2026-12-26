# FT 服务器（Server）跨架构编译、发布与 Linux 部署指南

本文专门说明 FT 中转服务器（包含常驻传输服务 `server-transfer-server` 与 SSH 管理工具 `server-transfer-admin`）的**编译发布机制、ARM64/x86_64 跨架构打包方法、Linux 首次部署步骤、升级回滚及与客户端/授权台的衔接方式**。

---

## 1. 先理清核心问题：架构与编译环境

### 1.1 不需要专门的 Linux ARM / x86 机器来编译
- 服务端使用 **C# / .NET 10** 编写，**源码 100% 通用、与 CPU 架构无关**，只需维护一份源码目录（工作区根目录下新建 `server/`）。
- **.NET 10 支持在 Windows x64 开发机上直接交叉发布（Cross-publish）Linux 成品**，不需要登录目标服务器装 SDK 编译。
- 交叉发布仅要求开发机满足：
  1. 已安装 **.NET 10 SDK**；
  2. 首次发布某个目标架构时，能访问 NuGet 官方源（`nuget.org`）下载对应目标架构的微软运行时包和原生 SQLite 库（之后可走本地缓存）。

### 1.2 成品二进制严格区分架构（严禁混用）
虽然可以在 Windows 上一把打出来，但**生成的 Release 可执行文件严格绑定目标操作系统与 CPU 架构**，交付形式与客户端 EXE/APK 一致，按架构分目录存放、直接复制到对应服务器运行：

| 目标服务器执行 `uname -m` 的输出 | 对应架构 | .NET RID 参数 | 推荐 Release 成品目录 |
| :--- | :--- | :--- | :--- |
| `aarch64` / `arm64` | Linux ARM64（如 Oracle Cloud ARM、树莓派等） | `linux-arm64` | `release/linux-arm64/` |
| `x86_64` / `amd64` | Linux x86_64（主流通用云服务器） | `linux-x64` | `release/linux-x64/` |

> **红线**：`linux-arm64` 成品只能跑在 `aarch64` 服务器上，`linux-x64` 成品只能跑在 `x86_64` 服务器上；Windows 客户端 `.exe` 永远不能拿到 Linux 服务器上运行。

---

## 2. 在 Windows 开发机上编译发布（生成可复制成品）

进入服务器源码目录（工作区根目录的 `server/`，或旧基线 `FT/Server`），在 PowerShell 中按目标服务器架构执行对应命令。验证通过后，把两个架构的成品拷贝归档到工作区根目录的公共成品目录 `release/server-linux-arm64/` 与 `release/server-linux-x64/`，与源码彻底分开。

### 2.1 发布 Linux ARM64（`aarch64`）自包含单文件成品

```powershell
# 1. 发布常驻中转服务 (host)
dotnet publish .\host\server-transfer-server.csproj `
  -c Release -r linux-arm64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false `
  -o .\release\linux-arm64

# 2. 发布 SSH 管理程序 (admin)
dotnet publish .\admin\server-transfer-admin.csproj `
  -c Release -r linux-arm64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false `
  -o .\release\linux-arm64
```

### 2.2 发布 Linux x86_64（`x86_64`）自包含单文件成品

```powershell
# 1. 发布常驻中转服务 (host)
dotnet publish .\host\server-transfer-server.csproj `
  -c Release -r linux-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false `
  -o .\release\linux-x64

# 2. 发布 SSH 管理程序 (admin)
dotnet publish .\admin\server-transfer-admin.csproj `
  -c Release -r linux-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false `
  -o .\release\linux-x64
```

### 2.3 发布后核对成品（只需复制这两个无后缀二进制）
对应架构的 `release/<rid>/` 目录下最核心的交付物为两个独立可执行文件（服务器无需安装 .NET 运行时）：
- `server-transfer-server`（常驻 HTTPS / WebSocket 中转服务）
- `server-transfer-admin`（供 Windows 授权台通过 SSH 调用的管理 CLI）

建议发布后立刻记录 SHA-256 便于上传后校验：
```powershell
Get-FileHash .\release\linux-arm64\server-transfer-server, .\release\linux-arm64\server-transfer-admin -Algorithm SHA256
```

---

## 3. Linux 服务器首次全新部署流程

> 部署前提：一台具备 `systemd`、`openssl`、`iptables`、`sshd` 的 Linux 服务器（推荐 Ubuntu 22.04/24.04 或 Debian 12），且**磁盘空闲空间需明显大于 20 GiB**（服务端硬约束空闲磁盘不得低于 20 GiB，否则拒绝写入分块）。

### 步骤 1：确认服务器架构与磁盘余量
在 Linux 服务器上执行：
```bash
uname -m
df -h /srv /var/lib
```
根据 `uname -m` 选择上传 `linux-arm64` 或 `linux-x64` 对应的两个二进制。

### 步骤 2：上传可执行文件到服务器
在 Windows 端使用 `scp` 上传（替换 `<user>@<server-ip>` 和 `<rid>`）：
```powershell
scp .\release\<rid>\server-transfer-server .\release\<rid>\server-transfer-admin <user>@<server-ip>:/tmp/
```
在 Linux 服务器上安装到 `/opt/file-transfer/` 并校对权限与哈希：
```bash
sudo install -d -o root -g root -m 0755 /opt/file-transfer
sudo install -o root -g root -m 0755 /tmp/server-transfer-server /opt/file-transfer/server-transfer-server
sudo install -o root -g root -m 0755 /tmp/server-transfer-admin /opt/file-transfer/server-transfer-admin
rm -f /tmp/server-transfer-server /tmp/server-transfer-admin
sha256sum /opt/file-transfer/server-transfer-server /opt/file-transfer/server-transfer-admin
```

### 步骤 3：创建低权限系统账号与运行目录
`file-transfer` 仅作为无登录 Shell 的受限服务用户；将你的 SSH 管理员账号（如 `ubuntu`）加入 `file-transfer` 组，以便 `Authority` 通过 SSH 执行 `server-transfer-admin` 读写同一个 SQLite 状态库和数据目录：

```bash
ADMIN_USER="ubuntu"   # 替换为你的实际 SSH 登录用户名

sudo groupadd --system file-transfer 2>/dev/null || true
sudo useradd --system --gid file-transfer --home-dir /var/lib/file-transfer --shell /usr/sbin/nologin file-transfer 2>/dev/null || true
sudo usermod --append --groups file-transfer "${ADMIN_USER}"

sudo install -d -o file-transfer -g file-transfer -m 2770 /var/lib/file-transfer
sudo install -d -o root          -g file-transfer -m 0750 /srv/file-transfer
sudo install -d -o file-transfer -g file-transfer -m 0770 /srv/file-transfer/data
sudo install -d -o root          -g file-transfer -m 0750 /etc/file-transfer
```

> 关键点：`/var/lib/file-transfer` 使用 `2770`（SetGID）配合 systemd 的 `UMask=0007`，保证服务进程与 SSH 管理进程创建的 `state.db` / `state.db-wal` / `state.db-shm` 同组可读写。

### 步骤 4：生成自签 ECDSA P-256 HTTPS 证书并提取 SPKI 指纹
本系统不使用公共 CA，客户端直接固定服务器证书的 **SPKI SHA-256 指纹**。按你的实际域名和公网 IP 执行：

```bash
SERVER_DOMAIN="file.example.com"   # 替换为你的域名
SERVER_IP="1.2.3.4"                # 替换为你的服务器公网 IP

TMP_DIR=$(mktemp -d)
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "${TMP_DIR}/server.key"
openssl req -new -x509 -sha256 -days 3650 \
  -key "${TMP_DIR}/server.key" \
  -out "${TMP_DIR}/server.crt" \
  -subj "/CN=${SERVER_DOMAIN}" \
  -addext "subjectAltName=DNS:${SERVER_DOMAIN},IP:${SERVER_IP}" \
  -addext "basicConstraints=critical,CA:FALSE" \
  -addext "keyUsage=critical,digitalSignature" \
  -addext "extendedKeyUsage=serverAuth"

sudo install -o root -g file-transfer -m 0640 "${TMP_DIR}/server.key" /etc/file-transfer/server.key
sudo install -o root -g root          -m 0644 "${TMP_DIR}/server.crt" /etc/file-transfer/server.crt
rm -rf "${TMP_DIR}"
```

**提取客户端必须填写的“服务器公钥固定值（SPKI SHA-256 Base64）”**：
```bash
openssl x509 -in /etc/file-transfer/server.crt -pubkey -noout \
  | openssl pkey -pubin -outform DER \
  | openssl dgst -sha256 -binary \
  | openssl base64
```
把输出的一行 Base64 字符串保存好，填入 Windows 与 Android 客户端的服务器设置中。

### 步骤 5：配置 systemd 防火墙限流与沙箱常驻服务

#### 5.1 写入限流保护服务（`/etc/systemd/system/file-transfer-firewall.service`）
限制单 IP 并发连接与新建连接频率，抵御公网扫描与突发连接：
```ini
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
```

#### 5.2 写入主服务单元（`/etc/systemd/system/file-transfer.service`）
```ini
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
```

> 说明：现有旧脚本 `FT/Server/deploy/configure-server.sh` 硬编码了 `aarch64` 检查与旧域名/IP；在 `server/deploy/` 中需改为同时允许 `aarch64` 和 `x86_64` 并读取外部环境变量。

### 步骤 6：放行端口、启动服务并验证
```bash
sudo systemctl daemon-reload
sudo systemd-analyze verify /etc/systemd/system/file-transfer.service /etc/systemd/system/file-transfer-firewall.service
sudo systemctl enable --now file-transfer-firewall.service file-transfer.service

# 如启用了 UFW，放行 8443/tcp（云厂商安全组也需同步放行 TCP 8443 入站）
sudo ufw allow 8443/tcp comment 'file-transfer HTTPS'

# 检查服务状态与健康端点
sudo systemctl status file-transfer.service --no-pager
curl -k https://127.0.0.1:8443/health/live
# 预期返回: {"status":"live"}
```

### 步骤 7：授权台初始化与设备入网
1. 在管理员 Windows 上确认免密 SSH 已通（`ssh -o BatchMode=yes <user>@<server-ip> /opt/file-transfer/server-transfer-admin device list` 返回 `[]`）；
2. 打开 `server-transfer-authority.exe`，填入 SSH 目标（`<user>@<server-ip>`）和远端路径（`/opt/file-transfer/server-transfer-admin`），点击**初始化授权根**；
3. 在客户端填入服务器地址（`https://<domain>:8443`）与步骤 4 提取的 SPKI SHA-256 指纹；
4. 在授权台点击**开放注册 10 分钟** → 客户端发起申请 → 授权台核对六位码并批准 → 完成入网。

---

## 4. 服务器程序日常升级与回滚

`host` 与 `admin` 是两个完全独立的自包含可执行文件，升级互不覆盖 `/var/lib/file-transfer/state.db`、`/srv/file-transfer/data` 和 `/etc/file-transfer/server.*`。

### 4.1 仅升级 `admin`（不停主服务）
仅修改管理命令时无需重启 `host`：
```bash
TS=$(date -u +%Y%m%dT%H%M%SZ)
sudo install -d -o root -g root -m 0755 /opt/file-transfer/backups
sudo cp -a /opt/file-transfer/server-transfer-admin "/opt/file-transfer/backups/server-transfer-admin-${TS}"
sudo install -o root -g root -m 0755 /tmp/server-transfer-admin /opt/file-transfer/server-transfer-admin
rm -f /tmp/server-transfer-admin
/opt/file-transfer/server-transfer-admin device list
```

### 4.2 升级 `host`（常驻服务，更新公共库或协议时必做）
> 注意：哪怕只改了 `library/` 里的公共逻辑，也必须同时重新发布并更新 `host`（如涉及管理逻辑则同步更新 `admin`）。

```bash
TS=$(date -u +%Y%m%dT%H%M%SZ)
sudo install -d -o root -g root -m 0755 /opt/file-transfer/backups
sudo systemctl stop file-transfer.service

# 备份现有程序与数据库（强推荐）
sudo cp -a /opt/file-transfer/server-transfer-server "/opt/file-transfer/backups/server-transfer-server-${TS}"
sudo cp -a /var/lib/file-transfer/state.db "/opt/file-transfer/backups/state.db-${TS}"

# 替换并重启
sudo install -o root -g root -m 0755 /tmp/server-transfer-server /opt/file-transfer/server-transfer-server
rm -f /tmp/server-transfer-server
sudo systemctl start file-transfer.service

# 验证
sudo systemctl status file-transfer.service --no-pager
curl -k https://127.0.0.1:8443/health/live
```

### 4.3 快速回滚
```bash
sudo systemctl stop file-transfer.service
sudo cp -a /opt/file-transfer/backups/server-transfer-server-<TS> /opt/file-transfer/server-transfer-server
sudo systemctl start file-transfer.service
```

---

## 5. 迁移新服务器时的必查清单

更换 VPS 或域名/IP 时，必须同步完成以下 5 项，缺一不可：
1. **重新核对架构**：`uname -m` 决定使用 `linux-arm64` 还是 `linux-x64` 成品；
2. **重新签发 TLS 证书并提取新 SPKI Pin**：除非直接迁走旧 `/etc/file-transfer/server.crt` 与 `server.key`；
3. **更新双端客户端配置**：修改 `ServerUrl` 与 `ServerSpkiSha256`；
4. **更新 Windows 授权台配置**：修改 SSH 目标地址，并先在命令行确认一次 SSH 主机公钥信任；
5. **处理设备状态库**：
   - 若连同旧 `/var/lib/file-transfer/state.db` 一起迁移（且权限归一化为 `file-transfer:file-transfer` `0660`），所有已授权设备与原 Authority 根密钥可无缝继续使用；
   - 若新服务器从空库启动，需在授权台重新执行 `authority init`（若保留原管理员 CNG 根密钥则继续用同一根公钥）或重新批准设备。
