# Server Transfer

这里保存 Android、Windows 和自有服务器之间通过法兰克福服务器中继文件所需的全部代码与协议。

当前状态：服务器已部署运行；Windows 文件传输软件与 Android 服务器文件传输正式应用均已实现并完成编译检查。

后续开发必须严格按照 [IMPLEMENTATION_PLAN.md](./IMPLEMENTATION_PLAN.md) 的阶段顺序进行，每次只实施一个阶段。

阶段 1 产物包括：

- `shared/protocol/spec`：公开 API、事件和生命周期规范。
- `shared/security/spec`：固定签名编码、安全格式和黄金向量。
- `server/library`：SQLite、注册认证、双座位、单任务密文存储和清理。
- `server/host`：ASP.NET Core REST/WebSocket 进程。
- `server/admin`：仅经 SSH 使用的设备授权管理 CLI。

本阶段没有生成部署脚本，也没有连接或修改远程服务器。

阶段 2 新增：

- `authority-windows/library`：Windows CNG 不可导出根密钥、固定设备证书签发、SSH 管理和设置存储。
- `authority-windows/app`：可独立运行的 WPF 授权台，包含初始化、核对批准、在线设备、改名、撤销和全量重置。

授权台只调用 Windows 自带的 `ssh.exe`，不读取或保存现有 SSH 私钥。阶段 2 编译期间没有启动界面或连接服务器。

部署前安全加固已加入：服务端拒绝明文 HTTP 和 URL Token；新设备注册默认关闭，只能由授权台通过 SSH 开放十分钟，并受 IP 速率和 Pending 数量限制；核对码由服务器随机生成，批准同时绑定申请 ID、设备 ID 与完整公钥。
