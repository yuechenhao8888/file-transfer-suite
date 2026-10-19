using System.Text.Json.Serialization;

namespace ServerTransfer.Windows;

public sealed record EnrollmentCreateRequest(string DeviceName, string IdentityPublicKey, string Nonce, string Proof);
public sealed record EnrollmentCreatedResponse(string EnrollmentId, string PollingCredential, DateTimeOffset ExpiresAt, string ComparisonCode);
public sealed record EnrollmentStatusResponse(string Status, string? Certificate, string? RootSignature, string? RootPublicKey);
public sealed record ChallengeRequest(string DeviceId);
public sealed record ChallengeResponse(string SessionId, string Challenge, DateTimeOffset ServerTime, DateTimeOffset ExpiresAt);
public sealed record SessionCreateRequest(string DeviceId, string SessionId, string Certificate, string RootSignature, string Signature);
public sealed record SessionResponse(string AccessToken, string DeviceId, string DeviceName);
public sealed record RoleRequest(string Role);
public sealed record PeerResponse(string DeviceId, string DeviceName, string Role, string Certificate, string RootSignature);
public sealed record TransferCreateRequest(string TransferId, string ReceiverDeviceId, long TotalBytes, int TotalChunks, string Handshake);
public sealed record HandshakeRequest(string Handshake);
public sealed record TransferResponse(string TransferId, string SenderDeviceId, string ReceiverDeviceId, long TotalBytes, int TotalChunks, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string Handshake, string? PeerHandshake, string State);
public sealed record CommitRequest(string Data);
public sealed record AckRequest(bool Verified);
public sealed record ErrorResponse(string Code);

public sealed record EnrollmentDisplay(string EnrollmentId, string PollingCredential, string ComparisonCode, string DeviceId, string PublicKeyFingerprint, DateTimeOffset ExpiresAt);

public sealed record EndpointHandshake(int Version, string Role, string DeviceId, string EphemeralPublicKey, string SessionNonce, string NoncePrefix, string Certificate, string RootSignature, string Signature);

public sealed record ManifestDocument(int Version, IReadOnlyList<string> TopLevel, IReadOnlyList<ManifestEntry> Entries);
public sealed record ManifestEntry(string Path, string Type, long Size, int FirstChunk, int ChunkCount, DateTimeOffset LastModified);
public sealed record CommitDocument(int Version, long TotalBytes, int TotalChunks);
public sealed record SendFile(ManifestEntry Entry, string SourcePath);
public sealed record SendChunk(int Index, SendFile File, long Offset, int Length);
public sealed record SendPlan(ManifestDocument Manifest, byte[] ManifestBytes, IReadOnlyList<SendFile> Files, IReadOnlyList<SendChunk> Chunks, long TotalBytes, byte[]? MessageBytes = null);
public sealed record TransferDisplayItem(string Path, string Type, long Size);
public sealed record TransferProgress(string Stage, long CompletedBytes, long TotalBytes, int CompletedChunks, int TotalChunks, IReadOnlyList<TransferDisplayItem>? Items = null);
public sealed record TransferReceiveResult(IReadOnlyList<string> Paths, string? Message);

public sealed record ServerEventMessage(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("occurredAt")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("data")] System.Text.Json.JsonElement Data);

public sealed record ParsedDeviceCertificate(ushort Version, ulong Serial, string DeviceId, DateTimeOffset IssuedAt, byte[] PublicKey);

public class ClientException : Exception
{
    public ClientException(string message) : base(message) { }
    public ClientException(string message, Exception inner) : base(message, inner) { }
}

public sealed class ApiException(string code, int statusCode) : ClientException(Map(code))
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;

    private static string Map(string code) => code switch
    {
        "SERVER_FULL" => "服务器正在使用中",
        "TRANSFER_TOO_LARGE" or "PAYLOAD_TOO_LARGE" => "任务超过20GB",
        "INSUFFICIENT_STORAGE" => "服务器空间不足",
        "TRANSFER_EXPIRED" => "传输已超时",
        "TRANSFER_NOT_FOUND" => "传输任务已结束或被取消",
        "TRANSFER_REPLACED" => "传输任务已被替换",
        "UNAUTHORIZED" or "FORBIDDEN" or "AUTHORITY_NOT_INITIALIZED" or "ENROLLMENT_CLOSED" => "授权失败",
        _ => "传输失败"
    };
}
