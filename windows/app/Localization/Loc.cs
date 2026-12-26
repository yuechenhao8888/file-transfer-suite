using System.Globalization;
using FT.Windows.Infrastructure;

namespace FT.Windows.Localization;

public sealed partial class Loc : ObservableObject
{
    public static Loc Current { get; } = new();
    public bool IsChinese { get; private set; } = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";

    public void Toggle()
    {
        IsChinese = !IsChinese;
        OnPropertyChanged(string.Empty);
    }

    public string Pick(string zh, string en) => IsChinese ? zh : en;

    public string AppName => Pick("文件传输", "File Transfer");
    public string Summary => Pick("支持服务器、局域网与直连的跨设备文件及文字传输工具。", "Share files and text between devices via a server, a local network or Wi-Fi Direct.");
    public string Settings => Pick("设置", "Settings");
    public string Refresh => Pick("刷新", "Refresh");
    public string About => Pick("关于软件", "About");
    public string AboutTitle => Pick("关于本软件", "About");
    public string Releases => Pick("软件发布", "Releases");
    public string Website => Pick("在线工具", "Website");
    public string Email => Pick("联系邮箱", "Email");
    public string Copy => Pick("复制", "Copy");
    public string Copied => Pick("已复制", "Copied");
    public string Licenses => Pick("开源许可证", "Open Source Licenses");
    public string Close => Pick("关闭", "Close");
    public string Home => Pick("返回首页", "Home");
    public string SwitchHint => Pick("切换为英文 (Switch to English)", "Switch to Chinese (切换为中文)");
    public string Unexpected => Pick("程序遇到异常", "An unexpected error occurred");
}
