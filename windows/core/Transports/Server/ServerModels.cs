using System.Text.Json;
using System.Text.Json.Serialization;
using FT.Windows.Core.Storage;

namespace FT.Windows.Core.Transports.Server;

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
public sealed record TransferResponse(
    string TransferId,
    string SenderDeviceId,
    string ReceiverDeviceId,
    long TotalBytes,
    int TotalChunks,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string Handshake,
    string? PeerHandshake,
    string State);
public sealed record CommitRequest(string Data);
public sealed record AckRequest(bool Verified);
public sealed record ErrorResponse(string Code);

public sealed record EnrollmentDisplay(
    string EnrollmentId,
    string PollingCredential,
    string ComparisonCode,
    string DeviceId,
    string PublicKeyFingerprint,
    DateTimeOffset ExpiresAt);

public sealed record ServerManifestDocument(int Version, IReadOnlyList<string> TopLevel, IReadOnlyList<ManifestEntry> Entries);
public sealed record CommitDocument(int Version, long TotalBytes, int TotalChunks);

public sealed record ServerEventMessage(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("occurredAt")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("data")] JsonElement Data);

public sealed class ApiException(string code, int statusCode) : TransportException(MapCode(code))
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;

    private static string MapCode(string code) => code switch
    {
        "SERVER_FULL" => "服务器两个座位已满，请稍后再试",
        "TRANSFER_TOO_LARGE" or "PAYLOAD_TOO_LARGE" => "任务超过 20 GiB 上限",
        "INSUFFICIENT_STORAGE" => "服务器可用空间不足",
        "TRANSFER_EXPIRED" => "传输任务已超时过期",
        "TRANSFER_NOT_FOUND" => "传输任务已结束或被取消",
        "TRANSFER_REPLACED" => "传输任务已被新任务替换",
        "PAYLOAD_NOT_FOUND" => "传输数据尚未到达服务器",
        "COMMIT_NOT_FOUND" => "提交确认尚未到达服务器",
        "UNAUTHORIZED" or "FORBIDDEN" or "AUTHORITY_NOT_INITIALIZED" or "ENROLLMENT_CLOSED" => "服务器授权或权限验证失败",
        _ => $"服务器错误（{code}）"
    };
}
