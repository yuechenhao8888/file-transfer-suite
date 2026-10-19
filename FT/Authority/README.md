# 文件传输授权台

Windows x64 WPF 管理工具，通过系统 `ssh.exe` 连接服务器，开放或关闭设备注册、批准申请和管理已授权设备。

已撤销设备可使用“永久删除”：服务器清除设备、授权申请、认证挑战、会话和相关传输数据，刷新后不再出现在列表中。仍有效的设备需先撤销。删除后旧凭据无法登录，再次使用必须重新申请授权。

永久删除需要服务器安装支持 `device delete` 的新版 `server-transfer-admin`；仅替换授权台 EXE 不会更新服务器管理命令。服务器已于 2026-10-19 更新管理程序。当前单文件部署包位于 `FT/Server/release/admin-linux-arm64-singlefile/server-transfer-admin`，不需要替换或重启传输服务。

## 发布程序

`release/server-transfer-authority.exe` 是自包含单文件程序，内置 .NET 10 和 WPF 运行时，无需另装 .NET。使用时需安装 Windows OpenSSH 客户端，并配置可用的服务器 SSH 管理连接。

正式交付文件统一为 `FT/成果/server-transfer-authority.exe`，已包含永久删除功能；本目录的 `release/server-transfer-authority.exe` 和 `release/device-delete/server-transfer-authority.exe` 是相同版本的构建输出。

## 编译

在本目录运行：

```powershell
dotnet publish .\app\server-transfer-authority.csproj -c Release -o .\release
```

构建需要 .NET 10 SDK 和 NuGet 运行时包。全部源码和项目配置位于本目录内，不依赖旧测试目录或 FT/windows。
