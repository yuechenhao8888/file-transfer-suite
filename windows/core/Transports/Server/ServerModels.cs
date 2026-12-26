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

public sealed class ApiException(string code, int statusCode) : TransportException(new Notice(NoticeCode.ServerError, code))
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}
