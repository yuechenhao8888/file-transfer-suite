# Windows Prototype

独立 WPF 应用。当前 Wi-Fi 已在可信列表时，自动通过 UDP 发现并与最先出现的 Android 或 Windows 设备原子组对。组对后通过 TCP 明文发送文件与文件夹，接收端自动接收并用整文件 CRC32 校验。设备名称、设备 ID 和可信网络均由本软件在本机独立管理，与服务器版无关。

语法检查：

```powershell
dotnet build D:\Code_Project\file_transfer\trusted-lan-transfer\windows\prototype\trusted-lan-windows.csproj
```

包含 .NET 运行时的 Windows x64 Release：

```powershell
dotnet publish D:\Code_Project\file_transfer\trusted-lan-transfer\windows\prototype\trusted-lan-windows.csproj -c Release -o D:\Code_Project\file_transfer\trusted-lan-transfer\windows\release
```

可直接运行：`release\trusted-lan-transfer-windows.exe`。
