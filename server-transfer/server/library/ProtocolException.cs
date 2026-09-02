namespace ServerTransfer.Server;

public sealed class ProtocolException(string code, int statusCode) : Exception(code)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;

    public static ProtocolException BadRequest(string code) => new(code, 400);
    public static ProtocolException Unauthorized(string code = "AUTHORIZATION_FAILED") => new(code, 401);
    public static ProtocolException Forbidden(string code = "FORBIDDEN") => new(code, 403);
    public static ProtocolException NotFound(string code) => new(code, 404);
    public static ProtocolException Conflict(string code) => new(code, 409);
    public static ProtocolException TooLarge(string code) => new(code, 413);
    public static ProtocolException InsufficientStorage() => new("SERVER_STORAGE_FULL", 507);
}
