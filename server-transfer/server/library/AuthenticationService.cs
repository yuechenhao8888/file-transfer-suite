namespace ServerTransfer.Server;

public sealed class AuthenticationService(StateStore store, ServerOptions options, SeatManager seats)
{
    public async Task<ChallengeResponse> CreateChallengeAsync(ChallengeRequest request, CancellationToken cancellationToken)
    {
        ValidateDeviceId(request.DeviceId);
        var device = await store.GetDeviceAsync(request.DeviceId, cancellationToken);
        if (device is null || device.Revoked) throw ProtocolException.Unauthorized();
        var now = DateTimeOffset.UtcNow;
        var sessionBytes = SecurityCodec.RandomBytes(16);
        var record = new ChallengeRecord(Convert.ToHexString(sessionBytes).ToLowerInvariant(), request.DeviceId, SecurityCodec.RandomBytes(32), now, now + options.ChallengeLifetime, false);
        await store.CreateChallengeAsync(record, cancellationToken);
        return new(record.SessionId, Base64Url.Encode(record.Challenge), record.ServerTime, record.ExpiresAt);
    }

    public async Task<SessionResponse> CreateSessionAsync(SessionCreateRequest request, CancellationToken cancellationToken)
    {
        ValidateDeviceId(request.DeviceId);
        var certificate = Base64Url.Decode(request.Certificate);
        var rootSignature = Base64Url.Decode(request.RootSignature);
        var deviceSignature = Base64Url.Decode(request.Signature);
        var parsed = SecurityCodec.ParseCertificate(certificate);
        if (parsed.DeviceId != request.DeviceId) throw ProtocolException.Unauthorized();
        var root = await store.GetRootPublicKeyAsync(cancellationToken) ?? throw ProtocolException.Unauthorized();
        if (!SecurityCodec.Verify(root, certificate, rootSignature)) throw ProtocolException.Unauthorized();
        var device = await store.GetDeviceAsync(request.DeviceId, cancellationToken);
        if (device is null || device.Revoked || !device.Certificate.AsSpan().SequenceEqual(certificate) || !device.RootSignature.AsSpan().SequenceEqual(rootSignature)) throw ProtocolException.Unauthorized();
        var challenge = await store.ConsumeChallengeAsync(request.SessionId, request.DeviceId, cancellationToken);
        var message = SecurityCodec.SessionMessage(request.DeviceId, Convert.FromHexString(challenge.SessionId), challenge.Challenge, challenge.ServerTime);
        if (!SecurityCodec.Verify(parsed.PublicKey, message, deviceSignature)) throw ProtocolException.Unauthorized();
        var session = await seats.AcquireAsync(device.DeviceId, device.DeviceName, cancellationToken);
        return new(session.AccessToken, device.DeviceId, device.DeviceName);
    }

    public static void ValidateDeviceId(string value)
    {
        if (value.Length != 32 || !value.All(Uri.IsHexDigit)) throw ProtocolException.BadRequest("INVALID_DEVICE_ID");
    }
}
