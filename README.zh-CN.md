# File Transfer（文件传输）

[English](README.md) | **简体中文**

本仓库公开了 **File Transfer（文件传输）** 完整套件的源代码（**Source-Available，源码公开可审计**），涵盖 **Windows 客户端**、**Android 客户端**、**Linux 中转服务端**、**Windows 本地离线授权台** 及自动化部署脚本。客户端除了支持跨网络的 **「服务器传输」** 外，还内置 **「可信局域网」**（同一可信 Wi-Fi 下高速直传）与 **「Wi-Fi Direct」**（无路由器点对点直连）两种本地传输模式。在「服务器传输」中，本方案从三个层面保障数据与身份安全：**第一，传输层**全程使用 HTTPS / WSS（ECDSA P-256 证书），客户端不依赖外部 CA，而是直接校验服务器证书公钥的 **SPKI SHA-256 固定指纹（Pinning）**，防止中间人劫持与代理替换证书；**第二，数据层**实现完整的端到端加密（E2EE），每次传输前收发双方互验设备证书，通过临时 **ECDH P-256** 密钥交换并经 **HKDF-SHA256** 为文件清单、文件内容与提交确认分别派生独立的 256 位会话密钥，使用 **AES-256-GCM** 对文件名清单、文件分块和文字消息进行认证加密——中转服务器全程仅接触密文，无法读取或篡改任何内容，传输完成后自动清理暂存数据；**第三，身份与授权层**采用离线根证书体系，管理员的 **ECDSA P-256** 根私钥锁死在本机用户的 **Windows CNG** 密钥库中不可导出，服务器仅保存根公钥、无法自行签发设备，每台设备（Windows CNG / Android Keystore 独立身份密钥）必须经人工核对六位核对码与公钥指纹后由本地授权台签发证书方可入网。全套代码均完整公开，便于任何个人或组织独立审计与验证。

如果只需要本地传输（可信局域网或 Wi-Fi Direct），直接前往官方发布页 **[apps.tttlab.com](https://apps.tttlab.com)** 下载已编译好的 **Windows 客户端** 和 **Android 客户端** 即可使用，无需部署服务器。如需启用跨网络的 **「服务器传输」**，则需要**分别完成两处准备**：先从本仓库的 GitHub Releases 下载服务端与授权台发布包，把中转服务端部署到你自己的 Linux 服务器上，并在 Windows 电脑上配置本地授权台；同时前往 **[apps.tttlab.com](https://apps.tttlab.com)** 下载官方预编译的 **Windows 客户端** 和 **Android 客户端**（正式客户端统一在官网发布，本仓库 Releases 仅提供服务端与授权台部署包）。下文将详细介绍如何从零部署服务器并配置服务器传输。

---

## 部署前确认（流量、费用与磁盘）

**请先确认你的服务器适合中转文件。** 服务器需要接收、暂存并发出端到端加密后的密文数据。成功传送一个 10 GiB 的文件，服务器大约有 10 GiB 入站流量和 10 GiB 出站流量，协议开销和重试还会增加用量。请先查清套餐按出站还是双向计费、每月剩余流量、超额价格、带宽和磁盘余量。**如果资费不明、流量有限或磁盘紧张，请先不要启用服务器传输。** 超额可能产生额外账单、限速或停服，磁盘不足会导致传输失败，也可能影响同机运行的其他服务。

例如，每天传一次 10 GiB，30 天约有 300 GiB 入站、300 GiB 出站。只计出站的套餐要按约 300 GiB 加余量估算，双向合计的套餐要按约 600 GiB 加余量估算。建议先在云控制台设置流量、账单和磁盘告警。自动安装助手无法查询你的套餐或替你限制费用。

| 使用前要确认 | 判断方法 |
| --- | --- |
| 空闲磁盘 | 单次传输上限 20 GiB，中转存储上限 25 GiB。程序在 Linux 上检查根分区 `/`，写入后预计低于 20 GiB 空闲就会拒绝写入。建议安装后至少留 45 GiB 空闲，并为日志和备份另留空间。若 `/srv` 单独挂盘，还要保证该盘放得下中转数据 |
| 带宽 | 查看服务器的入站和出站带宽，特别是出站限速。实际速度还受发送端上行和接收端下行限制 |
| 用途 | 两台设备需要同时进入「服务器传输」。服务最多同时容纳两台在线传输设备，完成或清理任务后会删除中转数据，请在接收端保留需要的文件 |

**首次部署顺序**　分别获取「服务端与授权台发布包」和「各设备客户端」 → 在云平台准备服务器和 SSH 登录 → 双击 `FT-Setup.cmd` 选 1 → 在授权台初始化授权根 → 从授权台复制服务器地址与证书指纹填到客户端并逐台批准试传。默认端口可直接回车，只有公网 IPv4 也能完成。已有服务只查看地址和指纹时选 2。

## 1. 分别获取服务端发布包与客户端

虽然全套软件的源码均在本仓库公开供审计，但**预编译发布包在两处分别分发**：**服务端与授权台部署包**放在本仓库的 GitHub Releases，官方预编译的 **Windows / Android 正式客户端**统一在 **[apps.tttlab.com](https://apps.tttlab.com)** 提供下载。请分别下载，不要混放或互相覆盖。**无需自行编译源码或在 Linux 上安装 .NET SDK。**

### 1.1 服务端与授权台发布包（GitHub Releases）

在 Windows 11 x64 管理员电脑上，从 GitHub Releases 下载与客户端大版本匹配的服务端与授权台发布包，核实来源后解压到普通文件夹，例如 `C:\FT\server-release`。不要在压缩包里运行程序，不要单独移动启动器。以下路径均从解压后的发布包根目录算起。

| 位置 | 要保留的文件 | 用途 |
| --- | --- | --- |
| 根目录 | `FT-Setup.cmd`、`FT-Setup.ps1`、`README.md`、`README.zh-CN.md`、`LICENSE` | 双击 `FT-Setup.cmd` 启动助手，另一个脚本由它调用 |
| `server-linux-x64\` | 下表列出的全部 5 个文件 | 适用于 x86_64 的 Linux 服务器 |
| `server-linux-arm64\` | 下表列出的全部 5 个文件 | 适用于 aarch64 的 Linux 服务器 |
| `authority\` | `server-transfer-authority.exe` | 管理员在 Windows 上运行授权台，负责批准和撤销设备 |

**每个服务器目录内的 5 个文件**如下。建议原样保留两个架构目录，助手会识别服务器架构，只上传对应的一套。授权台和 SSH 私钥都不会上传。

| 文件 | 用途 |
| --- | --- |
| `server-transfer-server` | 常驻中转服务 |
| `server-transfer-admin` | 授权台通过 SSH 调用的管理程序 |
| `install-server.sh` | 首次安装、依赖检查、启动、备份和升级 |
| `configure-server.sh` | 创建服务账号、生成证书、配置服务和连接限流 |
| `SHA256SUMS.txt` | 助手在 Windows 和 Linux 两端核对文件完整性 |

若缺少助手或服务器文件，请重新下载完整发布包。校验清单能发现文件损坏，仍需自行确认下载来源可信。

### 1.2 参与传输的客户端（推荐前往 apps.tttlab.com 下载官方版）

GitHub Releases 不包含预编译客户端，请直接前往官网 **[apps.tttlab.com](https://apps.tttlab.com)** 下载对应系统的官方正式客户端（具体安装包文件名以发布页为准）：

- **Windows 电脑**：下载官方 Windows 客户端（通常为 `File Transfer.exe` 或对应版本的安装包）。管理员电脑也可以同时作为一台传输设备。
- **Android 手机**：在 Android 10 或以上手机下载并安装官方已签名的安装包。如果手头没有 Android 设备，也可以用两台 Windows 电脑完成验收。

## 2. 准备云服务器和登录凭据

### 2.1 先确定 SSH 登录方式

使用一个长期保留的 Windows 用户完成安装并运行授权台。助手和授权台都使用系统 OpenSSH。**已有能免交互登录服务器的 SSH 密钥时直接到第 2.2 节**。若云平台已经提供对应的 OpenSSH 私钥，例如 `.pem` 文件，妥善保管并记下完整路径，无需另外生成。

**没有密钥时**，双击 `FT-Setup.cmd`，输入 `3` 并回车。按提示两次输入同一个私钥口令，输入时屏幕不回显。生成后记住下面两个文件。

| 在 Windows 上的位置 | 怎么用 |
| --- | --- |
| `%USERPROFILE%\.ssh\ft_admin` | SSH 登录私钥。留在电脑上并加密备份，不能上传、发给他人或放进发布包 |
| `%USERPROFILE%\.ssh\ft_admin.pub` | 公钥。助手会显示以 `ssh-ed25519` 开头的完整一行。创建云服务器时粘贴到「SSH 公钥」并绑定该实例 |

已有同名文件时助手会停止，避免覆盖原密钥。可以用记事本打开 `ft_admin.pub` 重新复制公钥。如果服务器已经建好，优先使用云控制台为目标账号添加公钥。控制台没有此功能时按第 6.1 节操作。

**启用 Windows SSH 密钥代理（必须步骤）**：凡是使用**本助手选项 3 生成的 `ft_admin`**，或任何带口令、自定义文件名的私钥，都必须先启动 Windows 的 [SSH 密钥代理](https://learn.microsoft.com/zh-cn/windows-server/administration/openssh/openssh_keymanagement)（授权台无法弹窗询问私钥口令）。操作方法：按 `Win+R`，输入 `services.msc`，找到「OpenSSH Authentication Agent」，将启动类型改为「自动」，点击「应用」再点「启动」。如需管理员授权，完成后仍用原来的普通 Windows 用户运行助手。

### 2.2 在云控制台准备实例

1. 创建或选择一台支持 systemd 的 Linux 服务器，推荐 Ubuntu Server 24.04 LTS。首次安装助手也支持 Ubuntu 22.04 和 Debian 12。选择 x86_64 或 ARM64，绑定公网 IPv4，保留控制台或救援登录入口。
2. 确认能使用带 `sudo` 权限的普通用户登录，例如 `ubuntu`。使用刚才绑定了公钥的账号。如果云平台只给了 `root` 账号（国内云厂商常见情况），先按第 6.1 节创建普通管理员并写入公钥。
3. 从实例详情记下公网 IPv4、管理员用户名、SSH 端口。确保服务器能访问系统软件源和同步时间。若有域名，添加指向此 IPv4 的 A 记录，使用直接解析，关闭会替换证书的代理（如 Cloudflare 需使用灰色云朵「仅 DNS」）。没有域名可跳过。
4. 打开实例当前使用的「安全组」或「入站规则」，添加下表的 TCP 规则。保存并核对所选实例。保持现有 SSH 和救援入口可用。
5. 从可信的云控制台查到 SSH 主机指纹，留待首次连接核对。若控制台没有显示，在云平台的实例终端运行下面这一行，保留输出。

```bash
for key in /etc/ssh/ssh_host_*_key.pub; do ssh-keygen -lf "$key"; done
```

| 目标端口 | 允许的来源 | 用途 |
| --- | --- | --- |
| SSH 实际端口，通常为 `22` | 管理员电脑当前的公网出口 IPv4 加 `/32`（可在浏览器搜索“我的 IP”或在云安全组点“获取本机 IP”，写成如 `1.2.3.4/32`） | 上传文件和管理服务器。换网络或出口 IP 变化后需同步更新 |
| FT 端口，默认 `8443` | 管理员电脑和参与传输的设备所在网络 | 用于公网验收和传输。若要让手机从任意移动网络连接，可允许 `0.0.0.0/0` 访问此端口，这会让服务对整个 IPv4 互联网可达 |

无需开放数据库端口。云安全组和服务器本机防火墙会分别检查流量。助手会给已启用的 UFW 添加 FT 端口允许规则，来源限制请在云安全组中配置。

## 3. 双击助手完成首次安装

### 3.1 输入连接信息

在管理员电脑上双击发布包根目录的 `FT-Setup.cmd`，输入 `1` 并回车。仅对从未部署过 FT 的服务器选择此项。下表均为示例，要换成自己的真实值。

| 提示 | 示例 | 填写方法 |
| --- | --- | --- |
| 服务器公网 IPv4 | `203.0.113.10` | 填实例公网地址，示例地址不可用。不要填内网地址、协议或端口 |
| Linux 管理员用户名 | `ubuntu` | 默认值符合时回车。该账号将获得管理设备和读取服务器 TLS 私钥的权限 |
| SSH 端口 | `22` | 没修改过就回车 |
| FT 端口 | `8443` | 默认回车。自定义时选 1024～65535 中未被占用、与 SSH 不同且安全组已允许的端口 |
| FT 域名 | 留空 | 纯 IP 直接回车。已完成解析时可填 `ft.example.com`，不带协议、端口和路径 |

### 3.2 核对身份并确认安装

1. 首次连接可能提示 `Are you sure you want to continue connecting`。将提示的算法和 `SHA256:…` 与第 2.2 节同一算法的主机指纹逐字比对。完全一致才输入 `yes`。不一致或出现主机密钥变更警告时立即停止。
2. 如果系统已能用密钥登录，助手会直接显示架构。如果提示公钥认证失败并要求加载私钥，确认地址和账号正确后，使用助手生成的私钥直接回车，云厂商私钥则输入完整路径，按提示输入私钥口令。助手将密钥加载到当前用户的 SSH 代理，并重新测试免交互登录。
3. 核对目标账号、主机和架构。输入大写 `YES` 才开始上传和部署。需要 `sudo` 密码时输入 Linux 管理员的密码。云镜像允许免密 sudo 时不会询问。不要关闭安装窗口。
4. 等待助手打印授权台 SSH 地址和端口、管理程序路径、客户端 HTTPS 地址和 SPKI 指纹。**看到绿色「检查通过」才表示验收成功。** 后续配置好授权台后，也可以随时在授权台里直接查看并复制客户端 HTTPS 地址与 SPKI 指纹。窗口关闭后如需用助手重查，再次双击选 `2` 即可。

### 3.3 助手完成了什么

- 检测 CPU 架构并在上传前后核对 SHA-256。首次安装发现已有 FT 目录、服务文件或同名账号时会停止，避免误覆盖。
- 检查根分区余量、端口和本机防火墙，安装系统依赖并把两个程序放到 `/opt/file-transfer/`。安装时会显示分区余量，仍需根据计划传输的文件大小判断是否够用。
- 创建低权限服务用户和运行目录，把登录账号加入管理组。在 Linux 上生成 `/etc/file-transfer/server.key` 和 `server.crt`，设置数据库 `/var/lib/file-transfer/state.db` 的共享读写权限，使用 `/srv/file-transfer/data/` 暂存密文。
- 启用连接限流和 FT 服务，设置开机自启，检查本机健康接口。通过新的 SSH 会话读取证书指纹、检查设备列表，首次安装还会执行一次「关闭注册」验证管理写权限。
- 从管理员电脑访问公网 HTTPS 健康接口，并用从 SSH 获得的 [SPKI 指纹校验服务器公钥](https://curl.se/libcurl/c/CURLOPT_PINNEDPUBLICKEY.html)。公网验证失败时先看第 6 节，修复后选 `2`，不要重复安装。

**此时还需要生成授权根。** SSH 主机指纹用来验证登录的主机，SPKI 指纹用来识别 HTTPS 服务，设备公钥指纹用来核准申请。三个值不能混填。发布包中没有你自己的服务器地址、SSH 私钥、HTTPS 私钥、授权根或设备记录。

## 4. 在 Windows 初始化唯一授权根

**操作前先决定长期使用哪台电脑、哪个 Windows 账号。** 授权根用于签发设备证书，根私钥留在此账号的 Windows 密钥库。重装系统、删除用户或丢失电脑可能使你失去签发能力。复制授权台 EXE、设置文件或服务器数据库都无法单独恢复根私钥。

1. 以第 3 节测试成功的 Windows 用户打开服务端发布包中的 `authority\server-transfer-authority.exe`，选择「连接与根密钥」。
2. 按下表填写，点击「保存连接设置」。切到「待授权申请」点击「刷新」，确认没有 SSH 错误。
3. 回到「连接与根密钥」。只有当前显示「本机授权根：尚未初始化」且确认为新服务器时，才点击「初始化授权根」并确认。
4. 授权台在本机生成不可导出的 ECDSA P-256 根私钥，自动把对应公钥经 SSH 写入 `state.db`。看到「授权根已初始化」及「本机授权根：已就绪」后继续；此时授权台的「待授权申请」页顶部及「连接与根密钥」页底部也会自动显示客户端所需的服务器地址和证书指纹，方便随时复制。若上次初始化中断，保持同一账号和服务器，修复连接后重试初始化。

| 授权台字段 | 示例 | 填写规则 |
| --- | --- | --- |
| SSH 地址 | `ubuntu@203.0.113.10` | 与助手显示的 SSH 地址完全一致，不带 `https://` 或端口 |
| SSH 端口 | `22` | 使用助手显示的 SSH 端口 |
| 服务器管理程序路径 | `/opt/file-transfer/server-transfer-admin` | 保留此完整绝对路径 |

**不要用「全量重置（SSH）」排查连接问题。** 该操作会替换授权根、使全部旧设备失效并删除现有传输。掌握具备管理权限的 SSH 账号就能执行重置，务必保护该账号。

连接设置和密钥名称保存在 `%LOCALAPPDATA%\ServerTransferAuthority\settings.json`。不要删除它，也不要用同一授权台随意切换到另一个空库。当前界面已有本机根时会禁用「初始化授权根」，仅修改 SSH 地址不会把旧根公钥同步到新库。

## 5. 授权两台设备并完成第一次传输

### 5.1 在每台客户端填写服务器信息

分别在参与传输的设备上打开第 1.2 节单独下载的 **Windows 客户端**和 **Android 客户端**。授权台与 Windows 客户端是两个独立程序，管理员电脑参与传输时也要申请设备授权。

1. 打开客户端「设置」，给设备取便于识别的名称，例如「书房电脑」「我的手机」。
2. 选择有写入权限的「收件目录」。Android 按系统提示允许应用访问选定文件夹。
3. 在「服务器」区域填写下表两项（可直接在授权台「待授权申请」页顶部的「客户端连接信息」栏点击「复制」）。Windows 点击「保存全部设置」，Android 点击「保存」。已授权的 Android 设备要先点「修改」才能改地址。
4. 先保持在设置页，等授权台开放注册再提交。

| 客户端字段 | 要填的内容 |
| --- | --- |
| 服务器地址（HTTPS） | 授权台显示的服务器地址（只有 IP 时为 `https://203.0.113.10:8443`，使用直连域名时为 `https://ft.example.com:8443`）。不要附加 `/health/live`、`/api` 或 SSH 用户名 |
| 服务器证书公钥指纹 / 服务器证书指纹 | 授权台显示的 SPKI SHA-256 Base64 指纹原文。所有连接同一服务器的设备填写同一个值。不要粘贴证书文件内容、SSH 指纹或安装包散列值 |

### 5.2 一次批准一台设备

1. **授权台**　进入「待授权申请」，点击「开放注册 10 分钟」，确认出现开放成功提示。
2. **第一台客户端**　Windows 点「申请设备授权」，Android 点「申请授权」。保持页面打开，等候批准。客户端会自动准备身份密钥并显示六位核对码和申请编号。
3. **授权台**　点「刷新」，找到刚才的申请。对照真实设备屏幕核对名称、六位码和完整申请编号。六位码可能显示为两组三位，前导零也要核对。
4. **核对设备身份**　授权台显示完整公钥指纹，客户端显示前 16 个十六进制字符。忽略冒号、短横线和大小写，比较对应前缀。Windows 还应核对完整设备 ID。当前 Android 申请页不单独显示完整设备 ID。任何可见项目不一致、申请来历不明或无法核实时都不要批准。
5. **授权台**　点「批准授权」，复核弹窗后确认。客户端会自动轮询，等待显示「授权完成」或「服务器设备授权已完成」。在「已授权设备」刷新查看记录，尚未进入传输界面时显示离线是正常的。
6. **第二台客户端**　重复上述申请和批准操作。注册窗口已关闭时重新开放，单个申请过期时重新申请并核对新编号。
7. **授权台**　两台设备都成功后点击「关闭注册」。以后新增设备再临时开放即可。已授权设备可以在授权台关闭后继续使用服务器。

### 5.3 验收

1. 让电脑使用宽带，手机关闭 Wi-Fi 并使用移动数据，确保测试经过公网。
2. 两端都在首页选择「服务器传输」，Windows 点击「进入传输」，Android 点击「进入」。第一台等候对端，第二台进入后应看到连接成功。服务同时最多容纳两台在线传输设备。
3. 在 Windows 选择一个小文件，点击「开始发送」。在手机的收件目录打开文件，核对内容。再从手机发送一段文字，确认电脑收到。
4. 如果两端都成功，部署完成。保留服务器地址、端口、SPKI 指纹、管理员用户名、SSH 私钥的安全备份和授权台所在账号信息。日常传输无需一直打开注册。

## 6. 只有出错或缺少前置条件时才需要手动处理

### 6.1 账号和公钥

**云平台只提供 root 时**，从可信的云控制台以 root 登录，在 Ubuntu 或 Debian 创建普通管理员。下面使用 `ftadmin`，仅在该用户名尚不存在时执行（Debian 12 最小化镜像未预装 `sudo` 时会自动补装）。按提示设置 Linux 密码，其余个人信息可按回车跳过。

```bash
(command -v sudo >/dev/null || (apt-get update && apt-get install -y sudo)) && adduser ftadmin && usermod -aG sudo ftadmin && sudo -iu ftadmin
```

**注意**：上面创建完 `ftadmin` 并切入该账号后，云控制台当初绑定的 SSH 公钥只在 `root` 下，**必须紧接着在当前 `ftadmin` 会话中执行下面「手工添加公钥」整段命令**，把公钥写给 `ftadmin`，之后再回到 Windows 运行助手（助手里的「Linux 管理员用户名」填 `ftadmin`）。

**需要手工添加公钥时**，确保控制台当前用户就是要登录的普通管理员。执行 `whoami` 核对用户名，用户名不对应时先从 root 控制台执行 `sudo -iu ubuntu`（或 `sudo -iu ftadmin`），将示例换为实际用户名。复制以下整段，在提示后粘贴助手选项 3 显示的完整公钥行并回车。已有公钥会保留。

```bash
(
  set -e
  read -r -p 'SSH public key: ' pub </dev/tty
  [[ $pub == ssh-ed25519\ * ]] || { echo '需要以 ssh-ed25519 开头的公钥'; exit 1; }
  printf '%s\n' "$pub" | ssh-keygen -lf -
  mkdir -p ~/.ssh
  chmod 700 ~/.ssh
  touch ~/.ssh/authorized_keys
  chmod 600 ~/.ssh/authorized_keys
  grep -Fqx -- "$pub" ~/.ssh/authorized_keys || printf '\n%s\n' "$pub" >> ~/.ssh/authorized_keys
)
```

返回 Windows 重开助手。确认能登录前保留云控制台会话。详见 [Ubuntu 公钥登录说明](https://ubuntu.com/server/docs/how-to/security/openssh-server/)。

### 6.2 常见问题

| 现象 | 处理办法 |
| --- | --- |
| 双击后提示无法加载脚本 | 确认两个 `FT-Setup` 文件都已解压到同一目录。核实发布来源后，在原压缩包「属性」中检查是否有「解除锁定」，如有则勾选并重新解压。单位电脑有脚本策略限制时联系管理员 |
| 找不到 `ssh.exe`、`scp.exe`、`ssh-add.exe` 或 `ssh-keygen.exe` | 在 Windows「设置」中搜索「可选功能」，安装 [OpenSSH 客户端](https://learn.microsoft.com/zh-cn/windows-server/administration/openssh/openssh_install_firstuse)，重新打开助手 |
| SSH 超时、被拒绝 | 核对 IP、SSH 端口、管理电脑当前出口 IP 和安全组。通过云控制台检查 `sudo systemctl status ssh` 和 `sudo ss -lntp` |
| 无法加载私钥、免交互登录失败 | 检查第 2.1 节代理服务、私钥路径、私钥口令、Linux 用户名和对应公钥。不要选 `.pub` 文件。确保助手和授权台使用同一个 Windows 用户 |
| `Host key verification failed` | 按第 2.2 节核实云平台主机指纹。若密钥意外变化，先向云厂商确认原因，不要关闭主机校验 |
| 找不到文件或 SHA-256 不匹配 | 检查助手所在目录和服务器目录内的五个文件，从同一可信版本重新解压。不要手动修改校验清单 |
| 自定义防火墙默认拒绝 | 助手只自动处理已启用的 UFW 或 INPUT 默认允许的环境。即使有特定端口例外，其他默认拒绝策略也会阻止首次安装。请管理员按原防火墙体系部署，不要清空规则或全局放行 |
| 首次安装中断，重试提示已有路径 | 先选 2 检查已有服务。查看下方日志，保留已有数据库和证书。若中断发生在生成服务之前，需先由管理员核实残留文件，助手不会主动删除或覆盖 |
| 本机正常，公网超时 | 查安全组、路由、端口和本机入站规则。使用域名时在 Windows 运行 `Resolve-DnsName ft.example.com -Type A` 核实 IPv4。当前服务监听 IPv4，不要发布不可用的 AAAA 记录 |
| SPKI 指纹不匹配 | 在授权台点「刷新」或用助手选 2 重新读取。检查是否连错服务器、重建过私钥、启用了 TLS 代理（如 Cloudflare 橙色云朵）或漏掉末尾 `=`。确认原因后再改客户端 |
| curl 提示不支持 `--pinnedpubkey` | 更新 Windows 自带的 curl 或安装支持公钥校验的 curl 后选 2。不要取消指纹校验 |
| `AUTHORITY_NOT_INITIALIZED` | 确认授权台和客户端指向同一台服务器。新环境做第 4 节，迁移环境核对是否恢复原数据库 |
| `AUTHORITY_ALREADY_INITIALIZED` | 服务器已有另一个根。找回原授权台及 Windows 用户，先确认是否连错服务器，切勿直接重置 |
| 看不到申请或提示注册已关闭 | 重新开放注册，客户端重新提交，授权台点「刷新」，核对两端时间及申请是否仍有效 |
| 服务在线但传输失败 | 检查两台设备都已授权并进入服务器传输，退出占用名额的其他设备。检查收件目录权限、根分区及数据盘余量 |

**Linux · 仅在启动失败时查看日志**　可使用云控制台或 SSH 终端。限流服务显示 `active (exited)` 正常。若日志提示 `connlimit` 或 `hashlimit` 不可用，请确认服务器内核和虚拟化环境支持这两个 iptables 模块。

```bash
sudo systemctl status file-transfer-firewall.service file-transfer.service --no-pager
sudo journalctl -u file-transfer-firewall.service -u file-transfer.service -n 80 --no-pager
df -h / /srv/file-transfer/data /var/lib/file-transfer
```

## 7. 备份、升级和更换服务器

### 7.1 备份和升级

仅在现有服务运行正常时使用。**先结束传输、关闭注册和授权台，确保其他管理员暂停操作（不要在服务停止期间使用授权台操作数据库）。** 备份包含私钥和数据库，会占用服务器磁盘并短暂停止服务。备份时请保持助手窗口打开。

- **只备份**　双击助手选 `4`，输入 SSH 连接信息，核对主机后输入 `YES`。助手将现有程序、证书、状态库、暂存数据和服务定义打包到服务器的 `/var/backups/ft/`，检查压缩包可读性，输出 SHA-256 和文件路径，再启动服务。完成后可选 `2` 检查连接。
- **升级程序**　先查看版本说明，确认无需额外的配置或数据库迁移。下载并解压新版服务端发布包，双击**新版**助手选 `5`。使用当前端口和地址，确认后助手会先备份，再替换两个 Linux 程序，启动服务并重新检查。无需重新生成证书和授权根。
- **保管备份**　记录显示的文件名与校验值，通过受控加密备份系统另存到服务器之外。此包不包含 Windows 授权根私钥或管理员的 SSH 私钥。不要只复制运行中的 `state.db`，还可能存在未合并的 WAL 数据。

若升级后服务无法启动，查看第 6 节日志。助手不会自动回滚数据库。确认数据库格式兼容时，先把下方备份路径改成真实路径，在 Linux 恢复同一版本的两个程序。

```bash
(
  set -e
  backup='/var/backups/ft/请替换为实际备份文件名.tar.gz'
  sudo tar -tzf "$backup" >/dev/null
  sudo systemctl stop file-transfer.service
  sudo tar -xzf "$backup" -C / opt/file-transfer/server-transfer-server opt/file-transfer/server-transfer-admin
  sudo systemctl start file-transfer.service
)
```

数据库格式已变化时先保留当前状态，按对应版本的恢复要求处理。直接覆盖旧库会丢失备份后的变更，也可能恢复已撤销的设备。

### 7.2 更换 IP、证书或整台服务器

**固定域名不变，只更换 IP**　更新 DNS 的 A 记录、安全组和授权台 SSH 地址，重新核实 SSH 主机指纹。若客户端始终使用证书已包含的域名且服务继续使用原密钥，SPKI 不变。

**更换证书**　先用助手选 4 完成备份。在 Linux 将以下 `IP` 和可选的 `DOMAIN` 改为真实值，再执行整段。此操作会更换 HTTPS 私钥并重启服务，所有客户端都需要重新获取新指纹（在授权台刷新复制或用助手选 2 查看）并更新，授权根不受影响。普通升级跳过此步骤。

```bash
(
  set -e
  IP='203.0.113.10'
  DOMAIN=''
  [[ -n $IP && $IP != 203.0.113.10 ]] || { echo '请修改为真实地址'; exit 1; }
  san="IP:$IP"
  if [[ -n $DOMAIN ]]; then san="DNS:$DOMAIN,$san"; fi
  tmp=$(mktemp -d)
  trap 'rm -f -- "$tmp/server.key" "$tmp/server.crt"; rmdir "$tmp"' EXIT
  openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$tmp/server.key"
  openssl req -new -x509 -sha256 -days 3650 -key "$tmp/server.key" -out "$tmp/server.crt" \
    -subj "/CN=${DOMAIN:-$IP}" -addext "subjectAltName=$san" \
    -addext "basicConstraints=critical,CA:FALSE" -addext "keyUsage=critical,digitalSignature" \
    -addext "extendedKeyUsage=serverAuth"
  sudo install -o root -g file-transfer -m 0640 "$tmp/server.key" /etc/file-transfer/server.key
  sudo install -o root -g root -m 0644 "$tmp/server.crt" /etc/file-transfer/server.crt
  sudo systemctl restart file-transfer.service
)
```

**迁移整台服务器**　以下步骤只适用于由同一管理员将旧库迁往全新空机。

1. 旧机结束传输、关闭注册，使用助手选 4 备份。备份后在旧机执行 `sudo systemctl stop file-transfer.service`，避免两边产生不同记录。保留旧机以便恢复。
2. 新机按第 2、3 节全新安装。确认检查通过后，**暂时不要初始化授权根，不要注册任何设备**。新服务器只使用自己架构的程序和新生成的证书。
3. 通过受控备份系统把压缩包恢复到新机仅 root 可读的目录。在新机用 `sudo sha256sum 备份文件的完整路径` 核对原校验值。确认来源可信、校验一致后，在下方填入真实路径。此步骤会停止新服务并把新机空数据库及数据目录另存到原位置旁边，遇到旧文件会停止。

```bash
(
  set -e
  backup='/var/backups/ft/请替换为实际备份文件名.tar.gz'
  sudo tar -tzf "$backup" | grep -Fx 'var/lib/file-transfer/state.db'
  sudo test ! -e /var/lib/file-transfer.fresh
  sudo test ! -e /srv/file-transfer/data.fresh
  sudo systemctl stop file-transfer.service
  sudo mv /var/lib/file-transfer /var/lib/file-transfer.fresh
  sudo mv /srv/file-transfer/data /srv/file-transfer/data.fresh
  sudo tar -xzf "$backup" -C / var/lib/file-transfer srv/file-transfer/data
  sudo test -s /var/lib/file-transfer/state.db
  sudo chown -R file-transfer:file-transfer /var/lib/file-transfer /srv/file-transfer/data
  sudo chmod 2770 /var/lib/file-transfer
  sudo find /var/lib/file-transfer -maxdepth 1 -type f -name 'state.db*' -exec chmod 0660 {} +
  sudo systemctl start file-transfer.service
)
```

新机用助手选 2 验证。原授权台改为新 SSH 地址并保存，刷新核对已有设备，**不要再次初始化或重置**。客户端更新地址和新指纹，验证第 5.3 节。没有旧库时，旧设备记录不会随根公钥自动恢复。

### 7.3 丢失授权根怎么办

先检查是否登录了错误的 Windows 账号，能否回到原电脑和原用户，是否还能读取原来的设置文件。服务器里只有根公钥，无法用它恢复私钥。只要旧库和证书仍有效，已有设备可以继续工作。

确认原根不可用、确需重新签发且接受全部旧设备失效时，先备份、结束传输，用助手选 2 确认 SSH 管理权限。进入「连接与根密钥」，核对目标后选择「全量重置（SSH）」并确认。成功后按第 5 节逐台重新授权。**如果当前 Windows 用户仍有另一套正在使用的授权根，不能用它重置其他服务器。重置成功后授权台会删除原本机根密钥。**

## 许可说明

本仓库采用 **Source-Available（源码公开可审计）** 许可，版权所有 © 2026 TTT Lab，保留所有权利。任何个人与组织均可免费审计源代码、下载官方发布包或自行编译用于个人及组织内部自部署使用；严禁出售、转卖、出租、对外提供付费/托管服务、改名发布或未经书面许可的二次分发。完整条款见 [LICENSE](LICENSE)。
