using System.Security.Cryptography;
using System.Threading.Channels;

namespace ServerTransfer.Server;

public sealed class SeatManager(ServerOptions options, EventHub events, StateStore store)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, MutableSession> _byToken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MutableSession> _byDevice = new(StringComparer.Ordinal);
    private readonly Channel<bool> _seatVacancies = Channel.CreateUnbounded<bool>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    public ChannelReader<bool> SeatVacancies => _seatVacancies.Reader;

    public async Task<SessionContext> AcquireAsync(string deviceId, string deviceName, CancellationToken cancellationToken)
    {
        SessionContext created;
        SessionContext[] peers;
        List<string> removed = [];
        lock (_sync)
        {
            PruneLocked(removed);
            if (_byDevice.TryGetValue(deviceId, out var previous)) RemoveLocked(previous, false, removed);
            if (_byDevice.Count >= 2) throw ProtocolException.Conflict("SERVER_FULL");

            var token = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
            var session = new MutableSession(token, deviceId, deviceName, DeviceRole.None, DateTimeOffset.UtcNow);
            _byToken[token] = session;
            _byDevice[deviceId] = session;
            created = Snapshot(session);
            peers = _byDevice.Values.Where(item => item.DeviceId != deviceId).Select(Snapshot).ToArray();
        }

        await DeleteRecordsAsync(removed, cancellationToken);
        try { await store.SetActiveSessionAsync(created, cancellationToken); }
        catch
        {
            await RemoveTokenAsync(created.AccessToken, true, CancellationToken.None);
            throw;
        }

        events.Publish(deviceId, "seat.acquired");
        foreach (var peer in peers)
        {
            events.Publish(peer.DeviceId, "seat.peer_joined", new { deviceId, deviceName });
            events.Publish(deviceId, "seat.peer_joined", new { deviceId = peer.DeviceId, deviceName = peer.DeviceName });
        }
        return created;
    }

    public async Task<SessionContext> AuthenticateAsync(string token, bool touch, CancellationToken cancellationToken)
    {
        SessionContext candidate;
        List<string> removed = [];
        lock (_sync)
        {
            PruneLocked(removed);
            if (!_byToken.TryGetValue(token, out var session)) throw ProtocolException.Unauthorized();
            candidate = Snapshot(session);
        }
        await DeleteRecordsAsync(removed, cancellationToken);

        if (!await store.IsDeviceActiveAsync(candidate.DeviceId, cancellationToken))
        {
            await RemoveTokenAsync(token, true, CancellationToken.None);
            throw ProtocolException.Unauthorized();
        }

        if (!touch) return candidate;
        var persistActivity = false;
        lock (_sync)
        {
            if (!_byToken.TryGetValue(token, out var current)) throw ProtocolException.Unauthorized();
            var now = DateTimeOffset.UtcNow;
            current.LastSeen = now;
            if (now - current.LastPersistedAt >= TimeSpan.FromSeconds(4))
            {
                current.LastPersistedAt = now;
                persistActivity = true;
            }
            candidate = Snapshot(current);
        }
        if (persistActivity) await store.SetActiveSessionAsync(candidate, cancellationToken);
        return candidate;
    }

    public async Task<SessionContext> SetRoleAsync(string token, DeviceRole role, CancellationToken cancellationToken)
    {
        await AuthenticateAsync(token, true, cancellationToken);
        lock (_sync)
        {
            if (!_byToken.TryGetValue(token, out var session)) throw ProtocolException.Unauthorized();
            session.Role = role;
            var peer = _byDevice.Values.FirstOrDefault(item => item.DeviceId != session.DeviceId);
            if (peer is not null && role != DeviceRole.None && peer.Role == role)
                events.PublishMany(new[] { session.DeviceId, peer.DeviceId }, "seat.role_conflict");
            return Snapshot(session);
        }
    }

    public async Task<SessionContext?> GetPeerAsync(string deviceId, CancellationToken cancellationToken)
    {
        SessionContext? peer;
        List<string> removed = [];
        lock (_sync)
        {
            PruneLocked(removed);
            var found = _byDevice.Values.FirstOrDefault(item => item.DeviceId != deviceId);
            peer = found is null ? null : Snapshot(found);
        }
        await DeleteRecordsAsync(removed, cancellationToken);
        return peer;
    }

    public async Task<IReadOnlyList<SessionContext>> OnlineAsync(CancellationToken cancellationToken)
    {
        SessionContext[] online;
        List<string> removed = [];
        lock (_sync) { PruneLocked(removed); online = _byDevice.Values.Select(Snapshot).ToArray(); }
        await DeleteRecordsAsync(removed, cancellationToken);
        return online;
    }

    public Task HeartbeatAsync(string token, CancellationToken cancellationToken) => AuthenticateAsync(token, true, cancellationToken);
    public Task ReleaseTokenAsync(string token, CancellationToken cancellationToken) => RemoveTokenAsync(token, true, cancellationToken);

    public async Task ReleaseDeviceAsync(string deviceId, CancellationToken cancellationToken)
    {
        List<string> removed = [];
        lock (_sync) { if (_byDevice.TryGetValue(deviceId, out var session)) RemoveLocked(session, true, removed); }
        await DeleteRecordsAsync(removed, cancellationToken);
    }

    public async Task ReleaseAllAsync(CancellationToken cancellationToken)
    {
        List<string> removed = [];
        lock (_sync) { foreach (var session in _byDevice.Values.ToArray()) RemoveLocked(session, true, removed); }
        await DeleteRecordsAsync(removed, cancellationToken);
    }

    private async Task RemoveTokenAsync(string token, bool notify, CancellationToken cancellationToken)
    {
        List<string> removed = [];
        lock (_sync) { if (_byToken.TryGetValue(token, out var session)) RemoveLocked(session, notify, removed); }
        await DeleteRecordsAsync(removed, cancellationToken);
    }

    private void PruneLocked(List<string> removed)
    {
        var cutoff = DateTimeOffset.UtcNow - options.SessionIdleTimeout;
        foreach (var session in _byDevice.Values.Where(item => item.LastSeen < cutoff).ToArray()) RemoveLocked(session, true, removed);
    }

    private void RemoveLocked(MutableSession session, bool notify, List<string> removed)
    {
        var bothSeatsWereOccupied = _byDevice.Count == 2;
        _byToken.Remove(session.Token);
        if (_byDevice.TryGetValue(session.DeviceId, out var current) && ReferenceEquals(current, session))
        {
            _byDevice.Remove(session.DeviceId);
            removed.Add(session.DeviceId);
        }
        if (bothSeatsWereOccupied && _byDevice.Count < 2) _seatVacancies.Writer.TryWrite(true);
        if (notify)
            foreach (var peer in _byDevice.Values) events.Publish(peer.DeviceId, "seat.peer_left", new { deviceId = session.DeviceId });
    }

    private async Task DeleteRecordsAsync(IEnumerable<string> deviceIds, CancellationToken cancellationToken)
    {
        foreach (var deviceId in deviceIds.Distinct(StringComparer.Ordinal))
            await store.DeleteActiveSessionAsync(deviceId, cancellationToken);
    }

    private static SessionContext Snapshot(MutableSession item) => new(item.Token, item.DeviceId, item.DeviceName, item.Role, item.LastSeen);

    private sealed class MutableSession(string token, string deviceId, string deviceName, DeviceRole role, DateTimeOffset lastSeen)
    {
        public string Token { get; } = token;
        public string DeviceId { get; } = deviceId;
        public string DeviceName { get; } = deviceName;
        public DeviceRole Role { get; set; } = role;
        public DateTimeOffset LastSeen { get; set; } = lastSeen;
        public DateTimeOffset LastPersistedAt { get; set; } = lastSeen;
    }
}
