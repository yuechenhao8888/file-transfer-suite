# Wi-Fi Direct Transfer

本模块用于 Windows 与 Android 设备在没有互联网、路由器或既有局域网时自动组网并双向传输文件。Windows—Windows、Android—Android、Windows—Android 使用同一套协议；每个客户端都必须同时具备创建和加入临时 Wi-Fi 的能力。

Windows 与 Android 工程均已建立，使用同一认证、配对和文件传输协议。

## 自动发现与组对

- 软件使用固定 SSID 前缀 `DIRECT-FT-`，后接创建端的匿名设备标识；内置 63 位高强度 WPA2 密码不在界面或日志中显示。扫描端据此排除自己的热点并锁定具体对端。
- 每个空闲客户端始终循环执行“扫描固定网络 → 发现则加入 → 未发现则短暂创建网络”。创建时长和重试间隔随机错开，使同时启动的两个客户端最终形成一方创建、一方加入。
- 每台设备首次运行生成独立设备 ID。内部固定认证密钥用于 TCP 握手，不需要用户填写配对码。
- 两个从未配对的设备连接后，两端显示同一个随机六位确认码；用户在两端分别确认后保存为可信设备。
- 已可信设备以后自动确认。删除设备记录后，下次连接重新显示六位码。
- 一台设备同一时刻只进入一对。第三台设备持续扫描和重试，不抢占正在传输的设备。
- 当前连接断开、对端退出或心跳连续失败后，设备立即回到发现循环，无需重启软件。例如 A–B 断开后，B 可以自动扫描或建网并与等待中的 C 连接。
- 每轮发现前删除本软件写入的旧 WLAN 配置；加入失败时也删除所有已经写入的配置，避免 Windows 记住密码后自行连接本机热点或反复重连失效热点。
- Windows 扫描必须等到本轮 `WLAN_NOTIFICATION_ACM_SCAN_COMPLETE` 通知后才读取网络列表，并连续两轮看到同一设备才尝试加入。失败条目冷却 30 秒，期间转为建网，不追逐 WLAN 缓存中的失效热点。
- Windows 热点由同一 EXE 启动的隐藏守护进程持有。正常关闭时主程序发送停网命令；主程序崩溃或被单独结束时，守护进程通过父进程和命名管道断开立即调用 `Stop()`，然后自行退出。
- Android 只在用户点击“连接”后组网。进入后台时立即取消传输、释放加入的网络并移除本机创建的非持久 P2P 组；进程销毁时关闭 P2P 通道，不运行保活服务。

## 网络与传输

- Windows 建网使用 `WiFiDirectAdvertisementPublisher` 的 Legacy Group Owner；加入端通过 Windows WLAN API 扫描并连接。
- Android 建网使用非持久 `WifiP2pManager.createGroup`；加入端先等待本轮扫描完成，只接受 15 秒内真实存在且不是本机的 `DIRECT-FT-` 网络，再以完整 SSID 和固定 WPA2 密码发起唯一网络请求。首次加入仍可能显示不可绕过的系统确认，之后系统可以记住该应用与具体热点的授权。
- 临时网络不提供互联网共享。Windows 移动热点与 Wi-Fi Direct 冲突时，软件保留错误状态并继续重试。
- Wi-Fi 建立后双方通过固定 TCP 端口完成设备身份、链路 ID 和认证标签验证。
- 已配对设备视为可信，文件名、目录清单、文字和文件块均明文传输，不使用 TLS 或内容加密。
- 文件使用 8 MiB 顺序分块，每个文件结束时核对 CRC32。接收端先写入 `.part` 临时位置，所有文件校验成功后才移入收件目录；失败或断线删除未完成任务。
- 支持单文件、多文件、文件夹、空目录、零字节文件、Unicode 名称和双向连续传输。同名结果自动改名，不覆盖已有内容。
- 选择新一批本地文件时清除上一批已完成或已接收记录；接收项目没有本地源路径，不会被反向发送时误发回去。
- 发送端和接收端在任务进行时都可点击“取消传输”。发送端终止连接；接收端立即删除未完成的 `.part` 任务并使对端停止发送。

## 目录

```text
wifi-direct-transfer/
├─ README.md
├─ android/
│  └─ app/build/outputs/apk/debug/app-debug.apk
└─ windows/
   ├─ library/
   ├─ prototype/
   ├─ wifi-direct-windows.slnx
   └─ release/wifi-direct-transfer-windows.exe
```

## Windows 构建与发布

```powershell
dotnet build D:\Code_Project\file_transfer\wifi-direct-transfer\windows\wifi-direct-windows.slnx -c Release
dotnet publish D:\Code_Project\file_transfer\wifi-direct-transfer\windows\prototype\wifi-direct-windows.csproj -c Release -o D:\Code_Project\file_transfer\wifi-direct-transfer\windows\release
```

发布配置为 `win-x64`、自包含、托管程序集与原生 WPF 运行时全部嵌入。交付物只保留一个 EXE；启动时原生运行时由 .NET 自动释放到系统临时目录。

## Android 编译

```powershell
cd D:\Code_Project\file_transfer\wifi-direct-transfer\android
.\gradlew.bat assembleDebug
```

按项目约定只执行语法和编译检查；真实无线硬件、界面和文件传输由用户在两台设备上验证。
