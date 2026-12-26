namespace FT.Windows.Localization;

public sealed partial class Loc
{
    private string ServerError(string code) => code switch
    {
        "SERVER_FULL" => Pick("服务器两个座位已满，请稍后再试", "Both server slots are in use. Try again later."),
        "TRANSFER_TOO_LARGE" or "PAYLOAD_TOO_LARGE" => Pick("任务超过 20 GiB 上限", "This transfer exceeds the 20 GiB limit."),
        "INSUFFICIENT_STORAGE" => Pick("服务器可用空间不足", "The server is out of space."),
        "TRANSFER_EXPIRED" => Pick("传输任务已超时过期", "The transfer expired."),
        "TRANSFER_NOT_FOUND" => Pick("传输任务已结束或被取消", "The transfer has ended or was cancelled."),
        "TRANSFER_REPLACED" => Pick("传输任务已被新任务替换", "A new transfer replaced this one."),
        "PAYLOAD_NOT_FOUND" => Pick("传输数据尚未到达服务器", "The server hasn’t received the data yet."),
        "COMMIT_NOT_FOUND" => Pick("提交确认尚未到达服务器", "The server hasn’t received confirmation yet."),
        "UNAUTHORIZED" or "FORBIDDEN" => Pick("服务器授权或权限验证失败", "The server denied access. Check this device’s authorization."),
        "AUTHORITY_NOT_INITIALIZED" => Pick("服务器尚未初始化授权根", "The server’s root key hasn’t been set up yet."),
        "ENROLLMENT_CLOSED" => Pick("设备注册已关闭，请在授权台开放注册", "Enrollment is closed. Open enrollment in FT Authority first."),
        "RATE_LIMITED" => Pick("请求过于频繁，请稍后重试", "Too many requests. Try again later."),
        _ => Pick($"服务器错误（{code}）", $"Server error ({code})")
    };

    private string Diagnostic(string detail) => detail switch
    {
        "Base64Url value cannot be empty." => Pick("Base64Url 值不能为空。", detail),
        "Invalid Base64Url length." => Pick("Base64Url 长度无效。", detail),
        _ when IsChinese => detail,
        "Wi-Fi 客户端已经启动。" => "The Wi-Fi client is already running.",
        "临时网络已经启动。" => "The temporary network is already running.",
        "配置文件无法读取或已损坏。" => "The settings file is unreadable or damaged.",
        "设备名称必须为 1 到 100 个可见字符。" => "Use 1 to 100 visible characters for the device name.",
        "请先设置收件目录。" => "Choose a folder for incoming files first.",
        "服务器地址必须是有效的 HTTPS 地址（不含查询参数或锚点）。" => "Enter a valid HTTPS address without a query string or fragment.",
        "服务器公钥固定值（SPKI SHA-256）必须是有效的 Base64。" => "Enter the server’s SHA-256 public key fingerprint in Base64.",
        "服务器公钥固定值（SPKI SHA-256）解码后必须为 32 字节。" => "The server’s public key fingerprint must decode to 32 bytes.",
        "无法取得当前程序路径。" => "Couldn’t locate the application.",
        "请先选择文件或文件夹。" => "Select files or folders first.",
        "所选项目存在同名顶层路径。" => "Two selected files or folders have the same name.",
        "单次传输任务不能超过 20 GiB。" => "A single transfer can’t exceed 20 GiB.",
        "文件清单过大。" => "The file list is too large.",
        "请输入要发送的文字。" => "Enter some text to send.",
        "文字消息包含无效字符。" => "The message contains invalid characters.",
        "文字消息长度不能超过 2 MiB。" => "Messages can’t exceed 2 MiB.",
        "文字消息长度无效（上限 2 MiB）。" => "Invalid message length. The limit is 2 MiB.",
        "文字消息编码无效。" => "Invalid message encoding.",
        "文字消息清单无效。" => "Invalid message metadata.",
        "文件清单无效。" => "Invalid file list.",
        "文件清单条目无效。" => "Invalid file entry.",
        "目录清单条目无效。" => "Invalid folder entry.",
        "文件分块索引无效。" => "Invalid file block number.",
        "文件清单汇总信息无效。" => "The file totals don’t match the file list.",
        "检测到非法越界路径。" => "A file path points outside the destination folder.",
        "发送过程中源文件发生了变化，传输已中止。" => "Transfer stopped because a source file changed.",
        "传输编号无效。" => "Invalid transfer ID.",
        "文件首块顺序无效。" => "File blocks arrived out of order.",
        "无法打开本机设备身份密钥。" => "Couldn’t open this device’s identity key.",
        "Nonce 长度无效。" => "Invalid nonce length.",
        "会话签名参数无效。" => "Invalid session signature parameters.",
        "设备证书版本不受支持。" => "Unsupported device certificate version.",
        "设备证书无效。" => "Invalid device certificate.",
        "设备证书与公钥不匹配。" => "The device certificate doesn’t match the public key.",
        "对端设备证书验证失败。" => "Couldn’t verify the other device’s certificate.",
        "传输握手无效。" => "Invalid transfer handshake.",
        "传输握手签名无效。" => "Invalid signature in the transfer handshake.",
        "对端临时密钥无效。" => "The other device’s temporary key is invalid.",
        "加密数据无效。" => "Invalid encrypted data.",
        "文件分块长度无效。" => "Invalid file block size.",
        "局域网认证随机数无效。" => "Invalid local network authentication nonce.",
        "数据格式无效。" => "Invalid data format.",
        "公钥格式无效。" => "Invalid public key format.",
        "分块参数无效。" => "Invalid block parameters.",
        _ => detail
    };
}
