using System.Security.Cryptography;

namespace ServerTransfer.Server;

public sealed class EnrollmentService(StateStore store, ServerOptions options)
{
    public async Task<EnrollmentCreatedResponse> CreateAsync(EnrollmentCreateRequest request, CancellationToken cancellationToken)
    {
        if (await store.GetRootPublicKeyAsync(cancellationToken) is null) throw ProtocolException.Conflict("AUTHORITY_NOT_INITIALIZED");
        var openUntil = await store.GetEnrollmentWindowAsync(cancellationToken);
        if (openUntil is null || openUntil <= DateTimeOffset.UtcNow) throw ProtocolException.Forbidden("ENROLLMENT_CLOSED");
        var publicKey = Base64Url.Decode(request.IdentityPublicKey);
        var nonce = Base64Url.Decode(request.Nonce);
        var proof = Base64Url.Decode(request.Proof);
        var message = SecurityCodec.EnrollmentMessage(request.DeviceName, publicKey, nonce);
        if (!SecurityCodec.Verify(publicKey, message, proof)) throw ProtocolException.Unauthorized();

        var id = Convert.ToHexString(SecurityCodec.RandomBytes(16)).ToLowerInvariant();
        var pollingToken = Base64Url.Encode(SecurityCodec.RandomBytes(32));
        var now = DateTimeOffset.UtcNow;
        var comparisonCode = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
        var record = new EnrollmentRecord(id, SecurityCodec.DeviceId(publicKey), request.DeviceName.Trim(), publicKey,
            SecurityCodec.TokenHash(pollingToken), comparisonCode, now,
            now + options.EnrollmentLifetime, "pending", null, null);
        await store.CreateEnrollmentAsync(record, options.MaxPendingEnrollments, cancellationToken);
        return new(id, pollingToken, record.ExpiresAt, record.ComparisonCode);
    }

    public async Task<EnrollmentStatusResponse> GetAsync(string id, string pollingToken, CancellationToken cancellationToken)
    {
        var enrollment = await store.GetEnrollmentAsync(id, cancellationToken) ?? throw ProtocolException.NotFound("ENROLLMENT_NOT_FOUND");
        var supplied = SecurityCodec.TokenHash(pollingToken);
        if (!CryptographicOperations.FixedTimeEquals(supplied, enrollment.PollingHash)) throw ProtocolException.Unauthorized();
        if (enrollment.ExpiresAt <= DateTimeOffset.UtcNow && enrollment.Status == "pending") return new("expired", null, null, null);
        var root = enrollment.Status == "approved" ? await store.GetRootPublicKeyAsync(cancellationToken) : null;
        return new(enrollment.Status,
            enrollment.Certificate is null ? null : Base64Url.Encode(enrollment.Certificate),
            enrollment.RootSignature is null ? null : Base64Url.Encode(enrollment.RootSignature),
            root is null ? null : Base64Url.Encode(root));
    }
}
