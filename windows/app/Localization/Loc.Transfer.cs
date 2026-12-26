using FT.Windows.Core.Transports;

namespace FT.Windows.Localization;

public sealed partial class Loc
{
    public string Connection(ConnectionState state, string? peer) => state switch
    {
        ConnectionState.Connected => peer is null ? Pick("已连接", "Connected") : Pick($"已连接 · {peer}", $"Connected · {peer}"),
        ConnectionState.Transferring => peer is null ? Active : Pick($"传输中 · {peer}", $"Transferring · {peer}"),
        ConnectionState.WaitingForPeer => Pick("等待对端", "Waiting for a device"),
        ConnectionState.Connecting => Pick("连接中", "Connecting"),
        ConnectionState.AwaitingPairConfirmation => Pick("等待确认", "Awaiting confirmation"),
        ConnectionState.Error => Pick("未就绪", "Not ready"),
        _ => Pick("已断开", "Disconnected")
    };

    public string Added(int count) => Pick($"已添加 {count} 个项目", count == 1 ? "Added 1 item" : $"Added {count} items");
    public string TextFrom(string sender) => Pick($"收到来自 {sender} 的文字", $"Message from {sender}");
    public string Files => Pick("文件", "Files");
    public string SelectFiles => Pick("选择文件", "Add Files");
    public string SelectFolder => Pick("选择文件夹", "Add Folder");
    public string Clear => Pick("清空", "Clear");
    public string DropHint => Pick("拖拽文件或文件夹到此处", "Drop files or folders here");
    public string Text => Pick("文字", "Text");
    public string NoText => Pick("暂无文字记录", "No messages yet");
    public string Placeholder => Pick("输入要发送的文字…", "Type a message…");
    public string Shortcut => Pick("Enter 换行\nCtrl+Enter 发送", "Enter for a new line\nCtrl+Enter to send");
    public string SendText => Pick("发送文字", "Send Text");
    public string OpenInbox => Pick("打开收件目录", "Open Inbox");
    public string Cancel => Pick("取消传输", "Cancel Transfer");
    public string Send => Pick("开始发送", "Send Files");
    public string Pair => Pick("确认首次配对设备", "Pair a New Device");
    public string PairHint => Pick("请核对另一台设备上显示的 6 位核对码与公钥指纹是否完全一致：", "Check that the six-digit code and public key fingerprint match on both devices before you connect.");
    public string Reject => Pick("拒绝并忽略 30 秒", "Decline & Ignore for 30 Seconds");
    public string Accept => Pick("一致，信任并连接", "Trust and Connect");
    public string ChooseFiles => Pick("选择要发送的文件", "Choose Files to Send");
    public string ChooseFolder => Pick("选择要发送的文件夹", "Choose Folders to Send");
    public string Folder => Pick("文件夹", "Folder");
    public string Pending => Pick("待发送", "Queued");
    public string Active => Pick("传输中", "Transferring");
    public string Completed => Pick("已完成", "Completed");
    public string Cancelled => Pick("已取消", "Cancelled");
    public string Failed => Pick("失败", "Failed");
    public string Clipboard => Pick("已复制到剪贴板", "Copied to clipboard");
    public string TextSent => Pick("文字已发送", "Text sent");
}
