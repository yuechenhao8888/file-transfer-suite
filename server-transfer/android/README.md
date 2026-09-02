# Android 服务器文件传输

这是直接交付使用的 Android Studio 正式应用工程，不再建立 prototype。

- 模块：`app`
- 包名：`xyz.p987168.file`
- 最低系统：Android 10（API 29）
- 编译与目标 API：36
- 身份私钥：Android Keystore ECDSA P-256，不可导出
- 传输：HTTPS/WSS、证书 SPKI 固定、ECDH P-256、HKDF-SHA256、AES-256-GCM、8 MiB 分块
- 文件入口：系统文件选择、系统文件夹选择、Android 分享菜单
- 接收位置：用户授权的系统文档树，权限持久化
- 文字：单条端到端加密消息；收到后按钮切换为“剪切”，复制并清空

编译：

```powershell
$env:GRADLE_USER_HOME="D:\Code_Project\file_transfer\.dev-cache\gradle"
$env:JAVA_HOME="C:\Program Files\Android\Android Studio\jbr"
.\gradlew.bat :app:assembleDebug
```
