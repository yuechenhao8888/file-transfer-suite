# FT 文件传输系统：项目结构、实现与维护说明

本文面向第一次接手项目的开发者，集中说明 FT 内的全部组件、代码职责、通信流程、依赖、构建和部署方式。内容以 2026-10-19 的 FT 源码及本次实际发布情况为准。

**FT 是正式工程根目录。** Windows、Android、服务器和授权台的有效工程文件都已收进本目录，编译时不需要仓库外层的 `server-transfer`、`trusted-lan-transfer`、`wifi-direct-transfer` 等早期测试工程。源码独立不等于无需开发环境：构建仍需相应 SDK、编译工具和依赖包。

## 1. 先理解整个系统

### 1.1 它解决什么问题

这是一套由 Windows 客户端、Android 客户端、Linux 服务器和 Windows 授权台组成的文件传输系统。用户在客户端选择一种传输方式，发送文件、文件夹或文字；客户端负责选择来源、连接设备、显示进度、处理取消和保存接收内容。

系统提供三条传输路线：

| 模式 | 适用场景 | 数据经过哪里 | 如何建立信任 |
| --- | --- | --- | --- |
| 服务器传输 | 两台设备不在同一网络，或需要通过互联网通信 | 发送端 → HTTPS 服务器暂存密文 → 接收端 | 管理员签发设备证书、客户端验证服务器公钥、双方验证握手 |
| 可信局域网 | 两台设备处于用户认可的 Wi-Fi 网络 | 两台设备通过 TCP 直接通信，UDP 负责发现 | 用户在本机把当前网络加入可信列表 |
| Wi-Fi Direct | 附近设备建立临时无线网络后直接传输 | 临时 Wi-Fi 内的 TCP 连接 | 首次核对六位码、记住设备，再次连接自动确认 |

客户端每次只进入一个模式。服务器和授权台只参与第一条路线；局域网与 Wi-Fi Direct 不需要访问服务器，也不需要管理员签发服务器模式的设备证书。

### 1.2 六个一级目录

```text
FT/
├─ README.md          本文：整体接手入口
├─ windows/           Windows 统一传输客户端，包含自己的三个传输核心库
├─ android/           Android 统一传输客户端，包含自己的三套 Kotlin 实现
├─ Server/            Linux 服务器：常驻 HTTP 服务、SSH 管理命令和部署脚本
├─ Authority/         Windows 授权台：管理员使用的独立桌面软件
├─ logo/              共用图标的 SVG 源文件
├─ 成果/              正式交付文件：Windows 客户端、Android APK、Windows 授权台
└─ AUDIT_REPORT.md    早期审计草稿，不是当前功能、发布状态或验收结论
```

`bin`、`obj`、`build`、`.gradle` 是生成目录或缓存；`release` 保存发布产物。接手源码时，应以项目文件和源码为准，不依赖这些目录里以前留下的 DLL、EXE 或恢复结果。

### 1.3 四个程序如何配合

```text
Windows 客户端 ── HTTPS / WebSocket ──┐
                                    ├── Server/host 常驻服务
Android 客户端 ── HTTPS / WebSocket ──┘          │
                                               ├── SQLite 状态库
Authority 授权台 ── SSH ── Server/admin 命令 ────┘

Windows / Android 客户端之间还可通过局域网或临时 Wi-Fi 直接通信。
```

授权台不转发文件，也不是必须始终开着的后台服务。它只在管理设备时启动，通过 SSH 执行服务器上的管理命令。常规文件传输由客户端和服务器常驻进程处理。

### 1.4 首次使用的完整顺序

1. 部署服务器主程序和管理程序，准备 HTTPS 证书、数据库目录和数据目录。
2. 在授权台配置 SSH 目标和远端管理程序路径，初始化授权根。
3. 在客户端设置设备名称、收件目录，以及正确的服务器地址和服务器公钥固定值。
4. 管理员在授权台点击“开放注册 10 分钟”。客户端提交授权申请。
5. 管理员核对申请编号、设备 ID、公钥指纹及六位码，批准设备。
6. 客户端保存设备证书、签名及授权根公钥，之后可以进入服务器传输模式。
7. 两台已授权设备连接服务器后，分别承担发送和接收角色，完成一次传输。

如果只使用可信局域网或 Wi-Fi Direct，则从客户端设置收件目录、配置网络信任或确认配对开始，不需要执行服务器授权步骤。

## 2. windows：Windows 传输客户端

### 2.1 定位和技术路线

入口工程是 `windows/FT.Windows.csproj`。这是 C# / .NET 10 的 WPF 桌面程序，使用 XAML 描述界面，以 ViewModel、属性通知和命令绑定驱动界面状态。

| 项目 | 当前实现 |
| --- | --- |
| 界面 | WPF、XAML、微软标准控件 |
| 目标框架 | `net10.0-windows` |
| 发布架构 | `win-x64` |
| 发布方式 | Release、自包含、单文件 EXE，原生运行库打包后按需解压 |
| 正式交付文件 | `成果/FT.Windows.exe`；构建默认输出到 `windows/release` |
| 运行时 | 内置 .NET 基础运行时与 Windows Desktop/WPF 运行时；本次产物为 10.0.11 |
| 额外第三方库 | 主程序及三个核心库没有显式第三方 NuGet 包引用 |
| 操作系统接口 | Windows CNG、Native WLAN API、系统网络接口、Windows PowerShell、防火墙管理工具 |

“自包含”表示用户无需另装 .NET，不表示程序脱离 Windows 系统组件。Wi-Fi 功能仍取决于无线网卡、驱动、系统权限与对应服务；不能把 x64 发布包理解为适用于任意 Windows 版本和 CPU 架构。

### 2.2 内部目录与依赖

```text
windows/
├─ FT.Windows.csproj
├─ App.xaml / App.xaml.cs
├─ MainWindow.xaml / MainWindow.xaml.cs
├─ ShellViewModel.cs
├─ SettingsViewModel.cs
├─ TransferSessionViewModel.cs
├─ TransferBackends.cs
├─ UnifiedSettingsStorage.cs
├─ NetworkEligibilityService.cs
├─ Sessions/
│  ├─ ServerSessionViewModel.cs
│  ├─ LanSessionViewModel.cs
│  └─ DirectSessionViewModel.cs
├─ Libraries/
│  ├─ ServerTransfer/        服务器通信、身份、加密和传输
│  ├─ TrustedLanTransfer/    Wi-Fi 信任、设备发现和 TCP 直传
│  └─ WifiDirectTransfer/    临时网络、配对和 TCP 直传
├─ Assets/                  实际编译使用的 ICO / PNG
├─ NuGet.Config
└─ release/
```

主工程只引用 `Libraries` 内的三个 `.csproj`，并用 `Compile Remove` 排除这些目录的源码直接编译；库源码由自己的项目编译，避免在 WPF 工程中被重复编译。三个库的 NuGet 配置路径也只指向 `windows/NuGet.Config`。

源码中保留了 `ServerTransfer.Windows.Prototype` 等历史命名空间。它们只是类型名称，不是对旧 prototype 工程的引用。

### 2.3 从启动到传输的调用关系

| 文件或目录 | 接手时应理解的职责 |
| --- | --- |
| `App.xaml.cs` | 配置统一设置存储，处理防火墙辅助进程入口，启动主窗口和界面异常处理 |
| `MainWindow.xaml` | 首页、设置页、统一传输页的界面和数据绑定 |
| `MainWindow.xaml.cs` | 系统文件/目录选择器、拖放、窗口加载和异步关闭 |
| `ShellViewModel.cs` | 页面导航、模式互斥、网络事件及首页周期检测、当前会话生命周期 |
| `NetworkEligibilityService.cs` | 检查服务器授权材料和连通性、可信 Wi-Fi、无线网卡是否存在 |
| `SettingsViewModel.cs` | 通用设置、授权申请、可信网络及已知设备管理 |
| `TransferSessionViewModel.cs` | 对外提供统一的文件列表、文字、状态、速度、进度和操作入口 |
| `TransferBackends.cs` | 将三个不同会话的状态与命令适配成统一传输页面使用的接口 |
| `Sessions/*SessionViewModel.cs` | 每种模式的 UI 状态、命令可用条件、发送/接收/取消、事件接收和资源释放 |
| `LocationService.cs` | 在资源管理器中定位文件或目录；不执行收到的文件 |
| `UnifiedSettingsStorage.cs` | 三个设置分区的 JSON 读取和原子替换保存 |

进入模式时，Shell 创建一个统一会话；统一会话创建所选模式的 backend；backend 持有对应 Session ViewModel；Session 再调用核心库。离开模式或退出程序时沿反方向释放资源。

因此，界面布局问题先看 XAML；按钮状态或显示不同步先看 ViewModel 与 backend；连接、加密、协议和文件问题看 `Libraries`。

### 2.4 已实现的用户功能

- 首页选择服务器、可信局域网或 Wi-Fi Direct，显示最低运行条件并提供重新检测。
- 同一套传输页显示本机、对端、文件列表、传输状态、速度和进度。
- 选择多个文件、文件夹，拖入文件，清空待发列表，发送和接收文字。
- 取消传输、返回首页、定位收件目录或列表中的路径。
- 设置统一设备名称和收件目录；配置服务器地址、公钥固定值和申请授权。
- 添加/删除可信 Wi-Fi；删除 Wi-Fi Direct 已知设备。
- 服务器连接断开后尝试重连；首次 Direct 配对通过异步弹窗核对六位码。

首页检查只证明最低条件满足。例如，“检测到 Wi-Fi 网卡”不等于热点一定能建起来；“本地已授权”也不等于服务器尚未撤销该设备。真正的认证和连接在进入模式后完成。

### 2.5 三个核心库分别如何工作

**ServerTransfer**

| 关键文件 | 职责 |
| --- | --- |
| `ClientSettings.cs` | 服务器地址、公钥固定值、设备证书材料、收件目录的保存和校验 |
| `IdentityKey.cs` | 在当前 Windows 用户 CNG 中创建、查找和使用设备签名私钥 |
| `EnrollmentCoordinator.cs` | 生成授权申请、轮询批准结果、验证并保存证书 |
| `ServerApi.cs` | HTTP 请求、服务器证书公钥固定验证、WebSocket 事件、心跳和会话令牌 |
| `CryptoCodec.cs` | 设备证书与握手签名验证，ECDH、HKDF、AES-GCM，加密数据编码 |
| `FilePlanBuilder.cs` | 将文件/目录展开成清单和 8 MiB 分块，验证接收路径和大小 |
| `TransferEngine.cs` | 发送角色切换、加密上传、接收轮询、解密、完整性检查和最终落盘 |

发送端和接收端通过有签名的临时密钥握手建立传输密钥。清单、内容和完成信息分别加密，服务器存放密文；客户端负责解密和检查。文字作为特定清单版本的一次小任务处理，大小上限为 64 KiB。

本次已修复 Windows 接收端把所有 HTTP 404 都视作“数据还没到”的问题：现在只重试 `PAYLOAD_NOT_FOUND` 和 `COMMIT_NOT_FOUND`；任务消失、过期或被替换会结束等待，并处理当前等待任务的终止事件。

**TrustedLanTransfer**

`WifiNetworkService.cs` 读取当前无线接口、网络配置名称、SSID、BSSID 和网关等信息，计算本机可信网络键。`LanSettingsStore.cs` 保存信任列表。`LanCoordinator.cs` 根据当前网络是否可信，启动或停止发现及传输服务。

`UdpDiscoveryService.cs` 使用 UDP 49735 和组播地址 `239.255.77.77`，配合广播发现设备。`TcpTransferHost.cs` 在动态 TCP 端口监听，该端口放入发现消息。协调器完成组对、心跳、文字和文件传输；`FilePlanner.cs` 建立文件清单；`Crc32Checksum.cs` 检查文件传输完整性。

这个模式的信任基础是“用户允许当前局域网”，内容没有应用层加密。CRC32 用于发现传输损坏，不是设备身份认证或防篡改签名。

**WifiDirectTransfer**

`DirectCoordinator.cs` 负责扫描、尝试加入、建网、首次确认、保存已知设备、心跳和断开后的重新发现。`NativeWifiClient.cs` 调用 Windows WLAN API 扫描及连接临时网络，并处理连接恢复和临时配置清理。

`WifiDirectHost.cs` 启动隐藏的系统 Windows PowerShell 子进程，由它调用 Windows 的 `WiFiDirectAdvertisementPublisher` 创建 Legacy Group Owner 网络；主进程通过标准输入输出控制启动和停止。因此不再直接把 Windows SDK 的大型 WinRT .NET 接口程序集装入客户端。

`PairAuthentication.cs` 定义发现网络、设备 token、配对标识、六位核对码和控制消息认证值。`TransferServer.cs` 在 TCP 45873 上处理配对、确认、心跳、文字和文件帧。文件采用分块与 CRC32 校验。

本模式不具备服务器模式那套设备证书和端到端内容加密。代码中有固定的协议共享材料，已知设备表也不能等同于服务器授权数据库。临时网络可能影响原 Wi-Fi，实际兼容性依赖网卡和驱动。

### 2.6 设置、私钥和接收文件

统一配置保存到 `%LOCALAPPDATA%/FileTransfer/settings.json`，分为 `server`、`lan`、`direct` 三个区。保存时先写临时文件，再替换正式 JSON。主程序启动时把这一存储注入三个库；库保留旧独立配置的回退读取能力，但独立启动和运行不需要旧配置文件或旧源码目录。

服务器模式设备私钥位于 Windows 当前用户 CNG 中，JSON 只保存密钥名称及公开授权材料。仅复制 EXE 或 JSON 到另一台电脑，不会复制原设备私钥。

Windows 的文件接收先写入收件目录内的 `.part` 暂存目录，检查完成后将顶层文件/目录移动到正式位置。同名内容会自动改名，不覆盖已有文件。失败或取消时尽力清理临时内容。多个顶层项目是逐个移动的，不能把整个批次称为一次数据库式原子提交。

### 2.7 构建、发布与体积

在 `FT/windows` 中执行：

```powershell
dotnet publish .\FT.Windows.csproj -c Release -o .\release
```

构建机需要 .NET 10 SDK。首次自包含发布需要对应架构的微软运行时包；`NuGet.Config` 使用官方 nuget.org 源。有缓存或离线包源时可以离线恢复，缺包时仍需下载。

当前 EXE 约 134 MiB，绝大部分是 .NET 和 WPF 运行时。它没有依赖第三方 UI 框架。旧版本曾打包 `Microsoft.Windows.SDK.NET.dll` 和 `WinRT.Runtime.dll`，两者合计约 24.2 MiB；当前改用系统接口和 PowerShell 调用后，发布包不再包含这两份程序集。

**SDK、运行时发布包、第三方库是不同概念。** 没有额外第三方库，不代表编译工具不需要微软运行时包。缓存可以清理，但以后重新发布可能需要再次下载。

## 3. android：Android 传输客户端

### 3.1 定位和技术路线

这是独立的 Android Gradle 工程，主模块是 `app`，应用 ID 为 `xyz.a987168.file`。使用 Kotlin、Jetpack Compose、Material 3 和 Android ViewModel，配合协程、平台网络 API、Android Keystore 及系统文档接口。

当前构建配置如下；项目声明的目标版本与开发机安装的工具版本需要分开理解：

| 项目 | 当前配置 | 含义及配置位置 |
| --- | --- | --- |
| 最低系统 API | `minSdk 29`（Android 10） | 最低安装要求，见 `app/build.gradle.kts` |
| 编译 / 目标 API | `compileSdk 37.2` / `targetSdk 37` | 编译配置为 `release(37) { minorApiLevel = 2 }`；目标 API 按主版本填写，不支持填写小数，见 `app/build.gradle.kts` |
| Android Build Tools | `37.0.0` | 显式固定构建工具版本，版本编号独立于 SDK Platform 37.2 |
| Gradle Wrapper | `9.6.0` | 构建工具，见 `gradle/wrapper/gradle-wrapper.properties`，同时固定发行包 SHA-256 |
| Android Gradle Plugin（AGP） | `9.4.1` | Android 构建插件，见 `gradle/libs.versions.toml` |
| Kotlin Compose 编译插件 | `2.2.10` | `org.jetbrains.kotlin.plugin.compose` 使用版本目录中的 `kotlin` 值；工程未单独声明 `org.jetbrains.kotlin.android` 插件 |
| Java 源码 / 字节码目标 | `11` / `11` | `compileOptions` 配置，不代表运行 Gradle 的 JDK 版本 |
| Compose BOM | `2024.09.00` | 统一约束 Compose 界面库版本，与 Compose 编译插件版本分别配置 |

准确版本以 `gradle/libs.versions.toml`、Wrapper 配置和 Gradle 脚本为准。升级构建工具不会自动提高 `minSdk`、`compileSdk` 或 `targetSdk`。

Android 并非“零第三方依赖”：

| 依赖 | 用途 |
| --- | --- |
| AndroidX Core KTX 1.18.0 | 平台兼容及 Kotlin 扩展 |
| Lifecycle Runtime KTX / ViewModel Compose 2.10.0 | 生命周期与 ViewModel 支持 |
| Activity Compose 1.13.0 | Activity 与 Compose 集成 |
| Compose UI、Material 3（BOM 2024.09.00） | 声明式界面和控件 |
| DocumentFile 1.1.0 | 操作用户授权的文档树与文件 |
| OkHttp 4.12.0 | HTTPS、WebSocket 和网络请求 |
| Gson 2.11.0 | 协议及设置的 JSON 序列化 |
| JUnit 4.13.2、AndroidX JUnit 1.3.0、Espresso 3.7.0、Compose Test（跟随 BOM） | 已声明的测试依赖，不代表已具备完整测试覆盖 |

Android 使用系统 Android Runtime，不打包 Windows 的 .NET/WPF 运行时，因此不能用 APK 和 Windows 自包含 EXE 的体积直接比较业务代码大小。

### 3.2 源码分布：四个包都在一个 app 内

以下路径均位于 `android/app/src/main/java`：

| 包目录 | 职责 |
| --- | --- |
| `xyz/a987168/file` | 正式应用入口、统一首页/设置/传输界面、权限与生命周期 |
| `xyz/p987168/file` | 服务器模式的 MainViewModel 和 `core` 实现 |
| `xyz/q987168/myapplication` | 可信局域网模式的 MainViewModel 和 `core` 实现 |
| `xyz/v987168/myapplication` | Wi-Fi Direct 模式的 MainViewModel 和 `core` 实现 |

`p/q/v` 包名是早期代码沿用的名字，不代表依赖外部 Android 工程。`settings.gradle.kts` 只包含 `:app`，上述实现均位于当前 `FT/android` 内。

### 3.3 界面、权限和生命周期

| 关键文件 | 职责 |
| --- | --- |
| `MainActivity.kt` | 创建三套 ViewModel，切换当前模式，申请权限，接收其他应用分享的文件 URI，处理前后台切换 |
| `FileTransferApp.kt` | 首页模式卡片、设置页面、服务器可用性刷新和统一设置动作 |
| `TransferScreen.kt` | 三模式共用的文字、文件选择、列表、进度、状态与取消界面 |
| `Eligibility.kt` | 检查本地授权及服务器 HTTPS 健康端点，核对固定公钥 |
| `AndroidManifest.xml` | 网络、Wi-Fi、定位、附近设备、旧版存储权限及分享入口声明 |

已实现文件、文件夹和文字收发、统一收件目录选择、设备名称、服务器授权申请、可信网络和已知 Direct 设备管理。应用还接收 `ACTION_SEND` / `ACTION_SEND_MULTIPLE` 的文件 URI，将它们送入选定模式的待发列表；这不等同于已经实现所有外部应用的文字分享格式。

收件目录通过系统 `OpenDocumentTree` 选择，并尝试持久保存 URI 读写权限；同一次选择会更新三个模式。文件来源使用系统文档选择接口，不依赖 Windows 式磁盘路径。

应用退入后台约 15 秒后会断开当前模式；没有把长时间传输托管给前台服务。锁屏或切换应用后，不能预期它一直在后台保持传输。当前 Manifest 固定竖屏，不要求所有设备都具备 Wi-Fi Direct 硬件。

### 3.4 三种模式在 Android 上的实现

**服务器模式**：`p.../core/ServerApi.kt` 使用 OkHttp 连接 HTTPS / WebSocket；`IdentityKeyStore.kt` 在 Android Keystore 中管理设备 EC 私钥；`CryptoCodec.kt` 实现与 Windows 对应的证书、握手及加密格式；`SourcePlanner.kt` 将文档 URI 展开为文件清单和分块；`TransferEngine.kt` 调度上传、下载、解密和结果保存。

**可信局域网**：`q.../core/LanCoordinator.kt` 协调发现、配对及传输，`TcpProtocol.kt` 定义 TCP 帧，`SourcePlanner.kt` 规划发送内容，`ReceiveSink.kt` 写入 SAF 文档树。当前 `WifiNetworkService.kt` 使用网关、IPv4 前缀和 DNS 组合识别网络，和 Windows 使用 WLAN 信息的网络键不同。两个设备各自在本机标记网络可信，不要求可信键跨平台相同。该组合也不是网络的密码学身份证明。

**Wi-Fi Direct**：`v.../core/AndroidWifiDirectManager.kt` 通过 `WifiP2pManager` 创建组，或用 `WifiNetworkSpecifier` 请求加入发现到的临时网络；网络请求与连接释放由 Android API 管理，可能出现系统确认界面。创建组时优先尝试支持的 5 GHz，再回退到 2.4 GHz。`DirectCoordinator.kt` 处理发现、配对、心跳和传输；`DirectProtocol.kt` 定义帧；`IncomingSession.kt` 管理接收暂存和 CRC32 校验。

这三套 Kotlin 实现与 Windows 对应库维护相同用途的协议，但不是共享一份二进制代码。修改消息字段、清单版本、分块规则或加密格式时，需要同步检查两端。

### 3.5 设置和文件落盘的实际差异

三个模式分别使用 SharedPreferences，存储名称仍为 `server-transfer`、`trusted-lan-transfer`、`wifi-direct-transfer`。统一设置页将设备名和收件目录同步写入它们；Android 没有使用 Windows 的单一 JSON 文件。

Android Keystore 私钥不在 SharedPreferences 中。卸载、密钥丢失或设备更换后，仅恢复设置不能恢复原设备签名能力。

接收文件的实现不能与 Windows 混为一谈：

| 模式 | Android 接收过程 |
| --- | --- |
| 服务器 | 通过 SAF 在目标文档树创建内容并写入；发生可捕获的失败时删除已创建项目 |
| 可信局域网 | `ReceiveSink` 直接写入目标文档树，失败时尝试删除已创建项目 |
| Wi-Fi Direct | 先写入应用的 incoming 暂存目录，校验通过后复制到目标文档树 |

进程被强制结束时，异常清理不一定执行；前两种模式不能保证正式收件目录永远没有残留半成品。Direct 的最终保存是文档接口上的复制，也不是 Windows 本地文件系统上的原子移动。

### 3.6 构建和交付

需要 Android SDK Platform 37.2、Build Tools 37.0.0、配套 Gradle JDK 和工程声明的依赖。可以用 Android Studio 打开 `FT/android`；使用它配置的兼容 Gradle JDK。Java 编译目标 11 不表示 Gradle 本身应使用 JDK 11。

工程已切换到 `android-37.2` 和 Build Tools `37.0.0`，不再指定 SDK Platform 36 或 Build Tools 36。`targetSdk = 37` 表示采用主版本 37 的目标行为；次版本 2 由编译 SDK 单独指定，最低支持仍为 Android 10。

`gradle.properties` 已设置 `android.builder.sdkDownload=false`，关闭本工程由 Android Gradle Plugin 自动补装缺失 SDK 组件的功能。缺少指定组件时应先在 SDK Manager 中手动安装；该设置不禁止 Maven 依赖下载，也不影响其他工程各自的 SDK 下载设置。

当前 IDE 配置选择 `#GRADLE_LOCAL_JAVA_HOME`，本地 `.gradle/config.properties` 将其指向 Android Studio 自带的 `jbr`；IDE 项目 JDK 标记为 `jbr-25`。这些是本机开发环境记录，命令行启动时还应检查实际使用的 JDK；复制工程到另一台电脑后需重新配置当地 SDK/JDK 路径。切换 SDK 37.2 后，离线 Gradle 配置检查通过；项目负责人随后完成 APK 编译并确认通过，正式成品为 `成果/FT-release.apk`。

在 `FT/android` 中执行：

```powershell
.\gradlew.bat assembleDebug
.\gradlew.bat assembleRelease
```

Linux/macOS 使用 `./gradlew`。Debug APK 通常位于 `app/build/outputs/apk/debug/app-debug.apk`；Release 输出位于 `app/build/outputs/apk/release`。

当前 Gradle 文件没有配置正式发布签名，`assembleRelease` 不能直接当成已完成签名交付。正式安装/升级包还需要受控保存的签名密钥及签名配置。不要把开发机 `local.properties` 的 SDK 路径当成源码必需内容。

Gradle 首次运行需要 Wrapper 发行包、Android 构建插件及 Maven 依赖，包源是 Google、Maven Central 和 Gradle Plugin Portal。Android APK 已由项目负责人完成编译并确认通过；本次归档直接使用该成品，不重新构建。

## 4. Server：服务器主服务、管理命令与部署

### 4.1 两个可执行程序，一个共用核心库

```text
Server/
├─ server-transfer-server.slnx
├─ host/        ASP.NET Core 常驻服务入口
├─ admin/       SSH 调用的命令行管理入口
├─ library/     认证、注册、座位、传输、SQLite 和清理逻辑
├─ deploy/      Linux 部署脚本与管理程序更新记录
└─ release/     生成的 Linux 发布文件
```

`host` 和 `admin` 都只引用本目录内的 `library`。技术路线是 C# / .NET 10、ASP.NET Core Minimal API、Kestrel、WebSocket 和 SQLite。

服务器核心库显式依赖 `Microsoft.Data.Sqlite 10.0.11`、`SQLitePCLRaw.bundle_e_sqlite3 2.1.12`，并引用 ASP.NET Core 框架。SQLite 的托管连接层和原生 SQLite 组件是服务端的实际依赖，不要套用 Windows 客户端“没有额外第三方包”的描述。

### 4.2 常驻服务负责什么

`host/Program.cs` 是 HTTP 入口：读取 `FileTransfer` 配置，注册核心服务、请求限流、WebSocket 和 API 路由，统一返回协议错误。服务器不做客户端 UI，也不解密传输内容。

| API 类别 | 入口路径 | 作用 |
| --- | --- | --- |
| 健康检查 | `/health/live` | 返回进程健康状态；不证明双端传输已经验证 |
| 注册申请 | `/api/v1/enrollments`、`/{id}` | 创建申请、使用轮询凭据领取审批结果 |
| 登录认证 | `/api/v1/sessions/challenge`、`/api/v1/sessions` | 签名挑战与会话令牌 |
| 座位和角色 | `/api/v1/sessions/peer`、`/role`、`/current` | 查询对端、切换发送/接收角色、离线 |
| 传输任务 | `/api/v1/transfers`、`/{id}` | 创建、查询、删除任务 |
| 传输数据 | `/{id}/handshake`、`/manifest`、`/chunks/{index}`、`/commit`、`/ack` | 握手、清单、密文分块、完成记录和接收确认 |
| 事件通道 | `/api/v1/events` | WebSocket 事件及客户端心跳 |

表中传输数据路径接在 `/api/v1/transfers` 后，座位子路径接在 `/api/v1/sessions` 后。管理员批准、撤销、永久删除和授权根操作没有对应的公开 HTTP 管理端点，走 SSH 管理程序。

### 4.3 核心文件与状态模型

| 文件 | 职责 |
| --- | --- |
| `ServiceRegistration.cs` | 注册状态存储、认证、座位、传输服务及后台清理任务 |
| `EnrollmentService.cs` | 检查注册窗口，验证申请签名，生成申请编号、轮询凭据和核对码 |
| `AuthenticationService.cs` | 校验设备证书、授权状态及一次性挑战签名 |
| `SeatManager.cs` | 维护在线设备、令牌、发送/接收角色、心跳和座位释放 |
| `TransferService.cs` | 单任务状态、密文文件保存、容量限制、确认及任务删除 |
| `StateStore.cs` | SQLite 表结构、设备与申请、挑战、会话摘要和传输状态的读写 |
| `SecurityCodec.cs` | 服务端需要的签名、证书格式、身份和编码校验 |
| `EventHub.cs` | 进程内的设备事件分发 |
| `CleanupService.cs` | 过期申请、挑战、会话及任务清理 |
| `SeatVacancyCleanupService.cs` | 服务启动及座位释放时清理关联传输 |
| `ServerOptions.cs` | 路径、容量、超时等默认值和常量 |

当前服务器是一个面向两台在线设备的传输中转站，不是多用户网盘：同时最多两个在线座位，数据库只允许一个当前传输任务。它不提供长期文件库、历史文件下载或断点续传。

当前主要限制：单任务最多 20 GiB，暂存容量上限 25 GiB，磁盘空闲量门槛 20 GiB；明文块为 8 MiB，加密块另含认证标签；待批准申请默认上限 10；注册窗口和申请有效期为 10 分钟；挑战有效期 1 分钟；会话空闲超时 15 秒；任务最长保留 24 小时。断开、替换或确认完成也可能更早删除任务。

### 4.4 数据库和文件分别保存什么

| SQLite 表 | 保存内容 |
| --- | --- |
| `settings` | 授权根公钥、注册窗口截止时间等服务器设置 |
| `enrollments` | 设备申请、公钥、轮询凭据哈希、核对码、状态及审批结果 |
| `devices` | 设备 ID、名称、公钥、证书、根签名、序列号、签发时间和撤销标记 |
| `challenges` | 一次性认证挑战、有效期和使用状态 |
| `active_sessions` | 便于管理端展示的在线设备摘要 |
| `transfers` | 当前任务参与者、大小、块数、握手和完成状态 |
| `chunks` | 分块索引及大小，随关联任务删除 |

密文清单、内容块和完成信息保存在任务数据目录中，不作为大 BLOB 全部塞进 SQLite。实时会话令牌和 WebSocket 分发则属于常驻进程内存状态。重启主服务会丢失这些实时会话，客户端需要重新连接。

### 4.5 管理命令和永久删除

`admin/Program.cs` 打开与主服务相同的 SQLite 和数据目录，执行命令后退出。默认数据库为 `/var/lib/file-transfer/state.db`，默认数据目录为 `/srv/file-transfer/data`；可通过 `--state`、`--data` 或对应环境变量覆盖。

| 命令 | 功能 |
| --- | --- |
| `authority init` | 设置授权根公钥；相同公钥的重复初始化可安全重试 |
| `authority reset` | 重置授权根并清理旧授权和相关任务 |
| `enrollment open / close` | 开放十分钟注册窗口或立即关闭 |
| `enrollment list / approve` | 列出待批申请、写入已签名的设备证书 |
| `device list / rename` | 查询设备及状态、修改名称 |
| `device revoke` | 标记设备撤销并清理相关传输和会话记录，设备仍保留在列表 |
| `device delete` | 永久删除已撤销设备及其关联记录 |

永久删除的具体过程是：检查设备已撤销 → 清理关联传输文件 → 在事务内再次检查状态 → 删除关联任务、申请、挑战、会话和设备行。有效设备必须先撤销，避免把普通改名或查看操作变成隐式失效。重复删除不存在的设备可以完成残留清理。

删除后旧证书不能重新登录，因为认证还要求数据库中存在有效设备。这里的“永久删除”指当前应用数据库和关联传输数据，不是清除服务器系统日志或外部历史备份。

### 4.6 构建 Linux ARM64 发布文件

当前部署脚本针对 Linux ARM64（`aarch64`），不能把 Windows x64 客户端 EXE 放到服务器执行。构建机需要 .NET 10 SDK、服务器 NuGet 依赖及 Linux ARM64 的运行时包。

在 `FT/Server` 中分别发布：

```powershell
dotnet publish .\host\server-transfer-server.csproj -c Release -r linux-arm64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false -o .\release\host-linux-arm64-singlefile

dotnet publish .\admin\server-transfer-admin.csproj -c Release -r linux-arm64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false -o .\release\admin-linux-arm64-singlefile
```

上述命令是正常发布入口，不依赖开发机某个固定的缓存路径。已有 `release/admin-linux-arm64` 是多文件发布结果；`release/admin-linux-arm64-singlefile/server-transfer-admin` 才是本次实际部署的单文件版本。两种输出不要混用。

### 4.7 部署和运维入口

当前默认客户端地址是 `https://file.987168.xyz:8443`；授权台默认 SSH 目标为 `ubuntu@92.5.64.232`。这些是当前环境默认值，不是协议常量。迁移服务器时，需要同步检查客户端 URL、公钥固定值、授权台连接设置和部署脚本。

| 服务器位置 | 用途 |
| --- | --- |
| `/opt/file-transfer/server-transfer-server` | 常驻传输服务可执行文件 |
| `/opt/file-transfer/server-transfer-admin` | SSH 管理程序 |
| `/var/lib/file-transfer/state.db` | 正式 SQLite 数据库 |
| `/srv/file-transfer/data` | 传输任务密文暂存目录 |
| `/etc/file-transfer/server.crt`、`server.key` | HTTPS 证书和私钥 |
| `file-transfer.service` | 常驻服务的 systemd 单元 |
| `file-transfer-firewall.service` | 部署脚本配置的防火墙服务 |

`deploy/configure-server.sh` 要求 root 和 aarch64，负责系统用户、目录权限、TLS 文件、systemd 和防火墙配置。它不会替你编译或上传二进制；运行前要求 `/opt/file-transfer` 中已存在两个可执行文件。脚本含当前域名、IP 和用户假设，换环境时需要调整。

管理程序与主服务是独立的自包含文件。仅给管理命令增加功能时，可以备份并替换 admin，无需替换或重启主服务。本次 2026-10-19 的部署采用这种方式；已确认主服务文件、PID 和设备记录未变，健康接口正常。备份位置和 SHA-256 记录在 `Server/deploy/README.md`，可用于回退。

只更新 admin，不会自动更新正在运行的 host。以后如果修改公共库中会影响主服务的逻辑，必须另行发布并部署 host，不能因为二者引用同一个源码项目就认为线上服务同步生效。

## 5. Authority：Windows 授权管理台

### 5.1 它与 Windows 传输客户端的区别

Authority 是给管理员用的独立 WPF 软件，不是传输客户端里的一个页面。管理员控制注册窗口、核对申请、签发设备证书及管理已授权设备；普通用户使用 `windows` 或 `android` 收发内容。

技术路线为 C# / .NET 10 / WPF，目标为 Windows x64，自包含单文件发布。没有额外第三方 NuGet 库。它依赖 Windows CNG 保存授权根私钥，调用系统 OpenSSH 客户端 `ssh.exe` 执行管理命令；SSH 登录认证由操作系统 OpenSSH 和既有配置处理，程序不读取或复制 SSH 私钥文件。

### 5.2 工程和调用链

```text
Authority/
├─ authority-windows.slnx
├─ Directory.Build.props
├─ NuGet.Config
├─ app/
│  ├─ server-transfer-authority.csproj
│  ├─ MainWindow.xaml / MainWindow.xaml.cs
│  ├─ MainViewModel.cs
│  └─ App.xaml / App.xaml.cs
├─ library/
│  ├─ server-transfer-authority-library.csproj
│  ├─ AuthorityCoordinator.cs
│  ├─ AuthoritySettings.cs
│  ├─ CngAuthority.cs
│  ├─ SshAdminClient.cs
│  └─ Models.cs / Base64Url.cs
└─ release/
```

操作链为：按钮 → `MainViewModel` 的异步命令 → `AuthorityCoordinator` → `CngAuthority` 或 `SshAdminClient` → 服务器 admin。

`MainViewModel.cs` 管理忙碌状态、选中项、列表刷新和操作确认。`AuthorityCoordinator.cs` 组织业务规则，例如批准前要求根密钥存在，永久删除前要求设备已撤销。`CngAuthority.cs` 生成不可导出的 ECDSA P-256 根私钥并签发设备证书。`SshAdminClient.cs` 组装受限格式参数，执行 `ssh.exe`、解析 JSON、处理连接超时和错误文本。

### 5.3 已实现的管理功能

- 配置 SSH 目标和服务器管理程序路径，保存连接设置。
- 初始化授权根；处理中断后保留的暂存密钥；通过 SSH 全量重置授权根。
- 开放十分钟注册窗口、关闭注册窗口、刷新待授权申请。
- 展示申请编号、设备 ID、设备名称、公钥指纹、六位码及有效时间，并批准申请。
- 查看设备在线、离线或已撤销状态，修改设备名称。
- 撤销设备授权，保留失效设备记录。
- 对已撤销设备执行永久删除，成功后移出列表并刷新服务器数据。

“永久删除”按钮只对已撤销项启用，并在执行前提示删除范围。服务器 admin 如果太旧、不认识 `device delete`，授权台会明确提示更新管理程序，不会只在界面中把设备隐藏掉。

### 5.4 三种密钥不要混淆

| 身份材料 | 保存在哪里 | 用途 |
| --- | --- | --- |
| 服务器 HTTPS 私钥 | 服务器 `/etc/file-transfer/server.key` | 建立 HTTPS，客户端固定其公钥 |
| 授权根签名私钥 | 管理员当前 Windows 用户的 CNG | 签发客户端设备证书 |
| 客户端设备私钥 | Windows CNG 或 Android Keystore | 证明设备身份、签名授权申请和认证握手 |

授权台设置保存在 `%LOCALAPPDATA%/ServerTransferAuthority/settings.json`，包含 SSH 目标、远端命令路径以及根密钥名称；根私钥本体不写入 JSON。

因此，EXE 免安装不意味着管理员身份可以随 EXE 一起复制。换 Windows 用户或电脑后，原根私钥不会自然迁移。当前提供的全量重置依赖可用 SSH 管理连接，不要求旧根私钥，但会使旧设备授权失效，需要重新批准。它不是常规“换台电脑打开软件”的无损迁移功能。

### 5.5 构建和当前成品位置

在 `FT/Authority` 执行：

```powershell
dotnet publish .\app\server-transfer-authority.csproj -c Release -o .\release
```

默认输出是 `release/server-transfer-authority.exe`，约 133 MiB，已包含 .NET/WPF；使用时还需要系统 `ssh.exe` 和可用的 SSH 登录配置。

**正式交付成品统一位于 `成果/server-transfer-authority.exe`，包含永久删除功能。** `Authority/release/server-transfer-authority.exe` 和 `Authority/release/device-delete/server-transfer-authority.exe` 是本机保留的相同版本构建输出。以后更新发布输出前先正常关闭正在运行的授权台。

本目录中的 `Directory.Build.props` 和 `NuGet.Config` 独立配置恢复及发布；工程没有指向 `windows` 或旧测试目录的项目引用。本次构建曾使用本机现有离线包源加速恢复，那是构建时的包来源，不是运行时或源码依赖。

## 6. logo：共用视觉资源

`logo/logo.svg` 是“飞行文件”图标的 SVG 源文件，画布为 512 × 512，用于保留可编辑的原始图形。它不是应用工程，没有运行时、网络服务或业务逻辑。

实际编译使用的资源已经分别放入平台项目：

- Windows：`windows/Assets/Logo.ico`、`Logo.png`，其中 ICO 用于 EXE 和窗口图标。
- Android：`android/app/src/main/res` 下的 drawable 与 mipmap 资源。

当前没有构建任务自动从 SVG 重新生成所有平台图标。修改 SVG 后，需要重新导出并替换对应平台资源，再编译；仅修改 SVG 不会让现有 EXE/APK 的图标自动变化。客户端构建也不会读取仓库外的旧 logo 目录。

## 7. 成果：正式交付文件

此目录统一保存本项目对外发布的三个成品，不收录 FT 以外旧实验项目的程序：

| 文件 | 用途 | 使用条件 |
| --- | --- | --- |
| `FT.Windows.exe` | Windows 统一文件传输客户端 | Windows x64；自包含 .NET/WPF |
| `FT-release.apk` | Android 统一文件传输客户端 | Android 10 及以上；使用 SDK 37.2 编译 |
| `server-transfer-authority.exe` | Windows 授权管理台，支持永久删除已撤销设备 | Windows x64；自包含 .NET/WPF；另需系统 OpenSSH 和管理员配置 |

三个二进制文件通过 [GitHub Release v1.0.2](https://github.com/yuechenhao8888/file-transfer-suite/releases/tag/v1.0.2) 分发，不作为大文件提交进 Git 历史。Git 只保留本目录的 `.gitignore`，因此克隆源码后需要从 Release 下载附件放入本目录。发布前以此目录的文件为准，避免误上传旧实验项目或各构建目录的其他版本。服务器程序保留在 `Server` 工程及部署环境中，不作为本次三个桌面/手机成品之外的附件发布。

## 8. 接手维护时需要把握的共同规则

### 8.1 哪一层改什么

| 需求或问题 | 优先阅读位置 |
| --- | --- |
| Windows 页面、按钮和状态显示 | `windows/MainWindow.xaml`、Shell、统一会话、backend、Sessions |
| Android 页面、权限和后台断开 | `android` 的 `a...` 包与对应模式 MainViewModel |
| 文件清单、分块、路径和落盘 | Windows 对应 Library 的 Planner/Engine/Coordinator；Android 对应 core |
| 服务器连接、证书或加密失败 | 两端 ServerApi、Identity、CryptoCodec，以及 Server 的 AuthenticationService |
| 局域网找不到设备 | 两端 Wi-Fi 判断、可信列表、UDP 发现、TCP 服务及系统防火墙 |
| Direct 建网、加入或配对失败 | 两端 DirectCoordinator、平台无线管理类、PairAuthentication |
| 注册开放、批准、撤销、删除 | Authority → SSH → Server/admin → StateStore / TransferService |
| 数据库状态或容量、清理问题 | Server/library 与正式服务器数据目录 |
| 发布体积或恢复依赖问题 | 各 `.csproj`、Gradle 脚本、NuGet/Maven 缓存和发布参数 |

### 8.2 跨平台修改需要同步考虑的内容

Windows 和 Android 是分别实现的客户端。服务器模式的证书字节格式、签名输入、Base64 编码、ECDH/HKDF 参数、AES-GCM 的 nonce/AAD、清单版本和块序号都属于互通协议；局域网和 Direct 的消息类型、字段和校验也一样。不能只改一端的序列化格式而假定另一端自动适配。

所有正式修改应在 FT 内完成；旧测试目录即使还留在磁盘，也不再是正式项目的维护来源。不要把新改动只写回旧库，再指望 FT 内的副本自动更新。

### 8.3 当前已知边界和没有完成的验证

- 三种传输模式都没有断点续传；失败后重新发送。
- 服务器当前只有两个在线座位和一个任务，不提供多人并发传输、网盘或离线长期收件箱。
- 服务器模式发送端仍把任务 HTTP 404 作为结束成功判断；取消和接收成功都可能删除任务。此前按范围要求只修复了 Windows 接收等待，没有修改这项成功判断。
- Android 服务器接收端的 `poll` 仍重试所有 404，没有同步 Windows 本次的错误码区分修复。
- Windows 收到重名文件后，底层会自动改名，但统一列表尚未完整回填实际路径；点击路径可能指向原同名文件。
- Android 服务器/局域网落盘与 Windows 不同；强制结束进程可能遗留不完整内容。
- 局域网可信标记、Direct 已知设备和服务器证书授权是三种不同机制，不可当作同一安全等级。
- Windows 客户端已在只含自身源码和资源的独立目录中编译发布；授权台及服务器 admin 已编译。服务端 admin 已部署并检查服务健康、主服务文件/PID 和设备记录保持不变。
- Android 已由项目负责人完成 APK 编译并确认通过；本次归档未另行执行跨平台双设备全流程传输、无线硬件兼容性测试或生产设备记录的永久删除验证。

这些边界说明当前实现到了哪里，不应把编译成功、健康接口正常或目录独立等同于全部业务场景已经实测。

### 8.4 成品、配置和源码的关系

| 内容 | 能否仅复制即可保留 |
| --- | --- |
| FT 源码目录 | 可独立保留；重新构建还需要 SDK 和声明的依赖包 |
| Windows 自包含 EXE | 可复制到兼容 Windows x64 系统，无需另装 .NET |
| 授权台自包含 EXE | 可复制程序，但仍需 SSH 配置和管理员 CNG 身份 |
| Android 安装包 | 必须是正确签名的 APK；升级还要求签名一致 |
| 客户端/授权台 JSON 或 SharedPreferences | 只保存设置和公开授权材料，不能替代系统密钥存储 |
| 服务器二进制 | 不包含正式数据库、TLS 私钥和传输目录；更新程序不能随意覆盖这些数据 |

NuGet 和 Maven 是包分发机制，不意味着下载的内容一定是第三方业务库。Windows 的自包含发布要打包微软运行时；Android 有 AndroidX、OkHttp、Gson 等依赖；Server 有 SQLite 相关依赖。缓存是开发环境的一部分，不是用户运行成品时必须访问的网络服务。

以后交付或备份时，同时记录源码提交、构建命令、成品架构和版本。新源码文件存在本地不等于已经进入 Git；已发布过某个 Release，也不等于其附件会随着本地重新编译自动更新。
