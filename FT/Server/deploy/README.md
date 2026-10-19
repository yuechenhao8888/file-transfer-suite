# 授权管理程序更新

2026-10-19 已部署支持 `device delete DEVICE_ID` 的 Linux ARM64 自包含单文件管理程序。

- 本地发布文件：`FT/Server/release/admin-linux-arm64-singlefile/server-transfer-admin`
- 服务器目标：`/opt/file-transfer/server-transfer-admin`
- 旧版备份：`/opt/file-transfer/backups/server-transfer-admin-20261019T082838Z`
- 新版 SHA-256：`73b78f15f6278dd9fd6f5ea383b66e7afe99ce68b1ee8dd8668b0ef2fa906d0d`

部署只替换了管理程序。传输服务可执行文件校验值和进程 PID 保持不变，健康接口返回 `live`。设备列表中的 9 条记录保持不变，未执行设备删除操作。新版管理程序的设备列表、申请列表命令已正常执行，命令帮助包含永久删除入口。
