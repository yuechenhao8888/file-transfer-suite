namespace ServerTransfer.Server;

public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw ProtocolException.BadRequest("INVALID_ENCODING");

        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized += (normalized.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw ProtocolException.BadRequest("INVALID_ENCODING") };
        try { return Convert.FromBase64String(normalized); }
        catch (FormatException) { throw ProtocolException.BadRequest("INVALID_ENCODING"); }
    }
}
