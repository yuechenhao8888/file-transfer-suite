namespace ServerTransfer.Authority;

public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized += (normalized.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new AuthorityException("服务器返回了无效的编码。", "The server returned invalid encoded data.") };
        try { return Convert.FromBase64String(normalized); }
        catch (FormatException exception) { throw new AuthorityException("服务器返回了无效的编码。", "The server returned invalid encoded data.", exception); }
    }
}
