using System.Text.Json.Serialization;

namespace ServerTransfer.Server;

public enum DeviceRole { None, Send, Receive }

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

public sealed record EnrollmentRecord(
    string Id, string DeviceId, string DeviceName, byte[] PublicKey, byte[] PollingHash,
    string ComparisonCode, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    string Status, byte[]? Certificate, byte[]? RootSignature);

public sealed record DeviceRecord(
    string DeviceId, string DeviceName, byte[] PublicKey, byte[] Certificate, byte[] RootSignature,
    long Serial, DateTimeOffset IssuedAt, bool Revoked);

public sealed record ChallengeRecord(
    string SessionId, string DeviceId, byte[] Challenge, DateTimeOffset ServerTime,
    DateTimeOffset ExpiresAt, bool Used);

public sealed record TransferRecord(
    string TransferId, string SenderDeviceId, string ReceiverDeviceId, long TotalBytes,
    int TotalChunks, byte[] Handshake, byte[]? PeerHandshake, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    string State, bool HasManifest, bool HasCommit, long StoredBytes);

public sealed record SessionContext(string AccessToken, string DeviceId, string DeviceName, DeviceRole Role, DateTimeOffset LastSeen);

public sealed record ServerEvent(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("occurredAt")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("data")] object? Data = null);
