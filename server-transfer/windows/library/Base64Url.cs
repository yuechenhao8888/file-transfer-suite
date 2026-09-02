namespace ServerTransfer.Windows;

public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ClientException("服务器返回的数据无效。");
        var text = value.Replace('-', '+').Replace('_', '/');
        text += (text.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new ClientException("服务器返回的数据无效。") };
        try { return Convert.FromBase64String(text); }
        catch (FormatException exception) { throw new ClientException("服务器返回的数据无效。", exception); }
    }
}
