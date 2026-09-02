# Wi-Fi Direct Windows 端

## 双电脑首次测试

1. 将 `release/wifi-direct-transfer-windows.exe` 分别复制到两台电脑。
2. 两台电脑打开 Wi-Fi，并关闭 Windows 自带的“移动热点”。
3. 两端运行程序；首次出现管理员确认时允许添加防火墙规则。
4. 软件会持续扫描 `DIRECT-FT-设备标识` 网络。它会忽略自己的热点；未发现其他设备时自动建网，两端无需选择角色。
5. 首次连接时核对两端弹出的六位数字完全相同，然后分别点击“确定”。
6. 状态显示“Wi-Fi Direct 已连接”后测试双向文件传输。

首次确认后会记住设备，以后自动连接。删除设置页中的可信设备记录可以重新执行六位码确认。断开后软件会自动恢复扫描和建网，不需要重启。

创建热点时会出现一个隐藏的同 EXE 守护进程。关闭主窗口、主程序崩溃或主进程被单独结束后，守护进程会停止热点并退出。

文件内容明文传输，接收端写入临时位置并执行整文件 CRC32 校验；校验成功才落入收件目录。

## 发布单文件

```powershell
dotnet publish .\prototype\wifi-direct-windows.csproj -c Release -o .\release
```

发布目录最终只保留 `wifi-direct-transfer-windows.exe`。程序包含 .NET 与 WPF 运行时，目标电脑不需要安装 .NET。
