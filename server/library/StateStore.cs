using Microsoft.Data.Sqlite;

namespace ServerTransfer.Server;

public sealed class StateStore(ServerOptions options)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = options.StateDatabase,
        Mode = SqliteOpenMode.ReadWriteCreate,
        DefaultTimeout = 5,
        Pooling = true
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.StateDatabase))!);
        Directory.CreateDirectory(options.DataDirectory);
        await using var connection = await OpenAsync(cancellationToken);
        await ExecuteAsync(connection, "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;", cancellationToken);
        await ExecuteAsync(connection, Schema, cancellationToken);
        await EnsurePeerHandshakeColumnAsync(connection, cancellationToken);
    }

    public async Task<byte[]?> GetRootPublicKeyAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT value FROM settings WHERE key='root_public_key'");
        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }

    public async Task SetRootPublicKeyAsync(byte[] publicKey, bool replace, CancellationToken cancellationToken = default)
    {
        SecurityCodec.ValidateP256PublicKey(publicKey);
        await using var connection = await OpenAsync(cancellationToken);
        var sql = replace
            ? "INSERT INTO settings(key,value) VALUES('root_public_key',$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value"
            : "INSERT INTO settings(key,value) VALUES('root_public_key',$value)";
        await using var command = Command(connection, sql, ("$value", publicKey));
        try { await command.ExecuteNonQueryAsync(cancellationToken); }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19) { throw ProtocolException.Conflict("AUTHORITY_ALREADY_INITIALIZED"); }
    }

    public async Task ResetAuthorityAsync(byte[] publicKey, CancellationToken cancellationToken = default)
    {
        SecurityCodec.ValidateP256PublicKey(publicKey);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            foreach (var sql in new[] { "DELETE FROM active_sessions", "DELETE FROM enrollments", "DELETE FROM challenges", "DELETE FROM devices", "DELETE FROM transfers", "DELETE FROM settings WHERE key='enrollment_open_until'", "INSERT INTO settings(key,value) VALUES('root_public_key',$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value" })
            {
                await using var command = Command(connection, sql, ("$value", publicKey));
                command.Transaction = (SqliteTransaction)transaction;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task<DateTimeOffset?> GetEnrollmentWindowAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT value FROM settings WHERE key='enrollment_open_until'");
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null ? null : DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(value));
    }

    public async Task SetEnrollmentWindowAsync(DateTimeOffset? openUntil, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var sql = openUntil is null
            ? "DELETE FROM settings WHERE key='enrollment_open_until'"
            : "INSERT INTO settings(key,value) VALUES('enrollment_open_until',$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        await using var command = Command(connection, sql, ("$value", openUntil?.ToUnixTimeSeconds()));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CreateEnrollmentAsync(EnrollmentRecord record, int maximumPending, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using (var window = Command(connection, "SELECT COUNT(*) FROM settings WHERE key='enrollment_open_until' AND CAST(value AS INTEGER)>$now", ("$now", now)))
            {
                window.Transaction = (SqliteTransaction)transaction;
                if (Convert.ToInt32(await window.ExecuteScalarAsync(cancellationToken)) != 1)
                    throw ProtocolException.Forbidden("ENROLLMENT_CLOSED");
            }
            await using (var cleanup = Command(connection, "DELETE FROM enrollments WHERE status='pending' AND expires_at<=$now", ("$now", now)))
            { cleanup.Transaction = (SqliteTransaction)transaction; await cleanup.ExecuteNonQueryAsync(cancellationToken); }
            await using (var count = Command(connection, "SELECT COUNT(*) FROM enrollments WHERE status='pending' AND expires_at>$now", ("$now", now)))
            {
                count.Transaction = (SqliteTransaction)transaction;
                if (Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken)) >= maximumPending)
                    throw new ProtocolException("ENROLLMENT_LIMIT", 429);
            }
        const string sql = """
            INSERT INTO enrollments(id,device_id,device_name,public_key,polling_hash,comparison_code,created_at,expires_at,status)
            VALUES($id,$deviceId,$name,$key,$poll,$code,$created,$expires,'pending')
            """;
            await using var command = Command(connection, sql,
            ("$id", record.Id), ("$deviceId", record.DeviceId), ("$name", record.DeviceName), ("$key", record.PublicKey),
            ("$poll", record.PollingHash), ("$code", record.ComparisonCode),
            ("$created", record.CreatedAt.ToUnixTimeSeconds()), ("$expires", record.ExpiresAt.ToUnixTimeSeconds()));
            command.Transaction = (SqliteTransaction)transaction;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task<EnrollmentRecord?> GetEnrollmentAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT id,device_id,device_name,public_key,polling_hash,comparison_code,created_at,expires_at,status,certificate,root_signature FROM enrollments WHERE id=$id", ("$id", id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadEnrollment(reader) : null;
    }

    public async Task<IReadOnlyList<EnrollmentRecord>> ListPendingEnrollmentsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT id,device_id,device_name,public_key,polling_hash,comparison_code,created_at,expires_at,status,certificate,root_signature FROM enrollments WHERE status='pending' AND expires_at>$now ORDER BY created_at", ("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<EnrollmentRecord>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadEnrollment(reader));
        return result;
    }

    public async Task<DateTimeOffset?> GetNextPendingEnrollmentExpiryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT MIN(expires_at) FROM enrollments WHERE status='pending'");
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null || value is DBNull ? null : DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(value));
    }

    public async Task ApproveEnrollmentAsync(string enrollmentId, ParsedCertificate parsed, byte[] certificate, byte[] rootSignature, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var enrollment = await GetEnrollmentAsync(enrollmentId, cancellationToken) ?? throw ProtocolException.NotFound("ENROLLMENT_NOT_FOUND");
            if (enrollment.ExpiresAt <= DateTimeOffset.UtcNow || enrollment.Status != "pending") throw ProtocolException.Conflict("ENROLLMENT_EXPIRED");
            if (parsed.DeviceId != enrollment.DeviceId || !parsed.PublicKey.AsSpan().SequenceEqual(enrollment.PublicKey)) throw ProtocolException.BadRequest("CERTIFICATE_MISMATCH");
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            const string insert = "INSERT INTO devices(device_id,device_name,public_key,certificate,root_signature,serial,issued_at,revoked) VALUES($id,$name,$key,$cert,$sig,$serial,$issued,0) ON CONFLICT(device_id) DO UPDATE SET device_name=excluded.device_name,public_key=excluded.public_key,certificate=excluded.certificate,root_signature=excluded.root_signature,serial=excluded.serial,issued_at=excluded.issued_at,revoked=0";
            await using (var command = Command(connection, insert, ("$id", parsed.DeviceId), ("$name", enrollment.DeviceName), ("$key", parsed.PublicKey), ("$cert", certificate), ("$sig", rootSignature), ("$serial", checked((long)parsed.Serial)), ("$issued", parsed.IssuedAt.ToUnixTimeSeconds())))
            { command.Transaction = (SqliteTransaction)transaction; await command.ExecuteNonQueryAsync(cancellationToken); }
            await using (var command = Command(connection, "UPDATE enrollments SET status='approved',certificate=$cert,root_signature=$sig WHERE id=$id", ("$cert", certificate), ("$sig", rootSignature), ("$id", enrollmentId)))
            { command.Transaction = (SqliteTransaction)transaction; await command.ExecuteNonQueryAsync(cancellationToken); }
            await transaction.CommitAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task<DeviceRecord?> GetDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT device_id,device_name,public_key,certificate,root_signature,serial,issued_at,revoked FROM devices WHERE device_id=$id", ("$id", deviceId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadDevice(reader) : null;
    }

    public async Task<IReadOnlyList<DeviceRecord>> ListDevicesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT device_id,device_name,public_key,certificate,root_signature,serial,issued_at,revoked FROM devices ORDER BY device_name");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<DeviceRecord>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadDevice(reader));
        return result;
    }

    public async Task RenameDeviceAsync(string deviceId, string name, CancellationToken cancellationToken = default)
    {
        name = SecurityCodec.ValidateDeviceName(name);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "UPDATE devices SET device_name=$name WHERE device_id=$id", ("$name", name), ("$id", deviceId));
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) throw ProtocolException.NotFound("DEVICE_NOT_FOUND");
    }

    public async Task RevokeDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "UPDATE devices SET revoked=1 WHERE device_id=$id", ("$id", deviceId));
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) throw ProtocolException.NotFound("DEVICE_NOT_FOUND");
    }

    public async Task DeleteRevokedDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var check = Command(connection, "SELECT revoked FROM devices WHERE device_id=$id", ("$id", deviceId)))
            {
                check.Transaction = (SqliteTransaction)transaction;
                var revoked = await check.ExecuteScalarAsync(cancellationToken);
                if (revoked is not null && Convert.ToInt32(revoked) == 0) throw ProtocolException.Conflict("DEVICE_NOT_REVOKED");
            }
            foreach (var sql in new[]
            {
                "DELETE FROM transfers WHERE sender_device_id=$id OR receiver_device_id=$id",
                "DELETE FROM enrollments WHERE device_id=$id",
                "DELETE FROM challenges WHERE device_id=$id",
                "DELETE FROM active_sessions WHERE device_id=$id",
                "DELETE FROM devices WHERE device_id=$id"
            })
            {
                await using var command = Command(connection, sql, ("$id", deviceId));
                command.Transaction = (SqliteTransaction)transaction;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> IsDeviceActiveAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT COUNT(*) FROM devices WHERE device_id=$id AND revoked=0", ("$id", deviceId));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    public async Task SetActiveSessionAsync(SessionContext session, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "INSERT INTO active_sessions(device_id,device_name,last_seen) VALUES($id,$name,$seen) ON CONFLICT(device_id) DO UPDATE SET device_name=excluded.device_name,last_seen=excluded.last_seen", ("$id", session.DeviceId), ("$name", session.DeviceName), ("$seen", session.LastSeen.ToUnixTimeSeconds()));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteActiveSessionAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "DELETE FROM active_sessions WHERE device_id=$id", ("$id", deviceId));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> ListActiveSessionsAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT device_id,last_seen FROM active_sessions WHERE last_seen>=$cutoff", ("$cutoff", (DateTimeOffset.UtcNow - timeout).ToUnixTimeSeconds()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken)) result[reader.GetString(0)] = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1));
        return result;
    }

    public async Task CreateChallengeAsync(ChallengeRecord record, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "INSERT INTO challenges(session_id,device_id,challenge,server_time,expires_at,used) VALUES($id,$device,$challenge,$time,$expires,0)", ("$id", record.SessionId), ("$device", record.DeviceId), ("$challenge", record.Challenge), ("$time", record.ServerTime.ToUnixTimeSeconds()), ("$expires", record.ExpiresAt.ToUnixTimeSeconds()));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ChallengeRecord> ConsumeChallengeAsync(string sessionId, string deviceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            ChallengeRecord? record;
            await using (var command = Command(connection, "SELECT session_id,device_id,challenge,server_time,expires_at,used FROM challenges WHERE session_id=$id", ("$id", sessionId)))
            {
                command.Transaction = (SqliteTransaction)transaction;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                record = await reader.ReadAsync(cancellationToken) ? new(reader.GetString(0), reader.GetString(1), (byte[])reader[2], DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)), DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)), reader.GetBoolean(5)) : null;
            }
            if (record is null || record.DeviceId != deviceId || record.Used || record.ExpiresAt <= DateTimeOffset.UtcNow) throw ProtocolException.Unauthorized();
            await using (var update = Command(connection, "UPDATE challenges SET used=1 WHERE session_id=$id", ("$id", sessionId))) { update.Transaction = (SqliteTransaction)transaction; await update.ExecuteNonQueryAsync(cancellationToken); }
            await transaction.CommitAsync(cancellationToken);
            return record;
        }
        finally { _gate.Release(); }
    }

    public async Task<TransferRecord?> GetTransferAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT transfer_id,sender_device_id,receiver_device_id,total_bytes,total_chunks,handshake,peer_handshake,created_at,expires_at,state,has_manifest,has_commit,stored_bytes FROM transfers LIMIT 1");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTransfer(reader) : null;
    }

    public async Task InsertTransferAsync(TransferRecord transfer, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "INSERT INTO transfers(transfer_id,sender_device_id,receiver_device_id,total_bytes,total_chunks,handshake,created_at,expires_at,state,has_manifest,has_commit,stored_bytes) VALUES($id,$sender,$receiver,$bytes,$chunks,$handshake,$created,$expires,$state,0,0,0)", ("$id", transfer.TransferId), ("$sender", transfer.SenderDeviceId), ("$receiver", transfer.ReceiverDeviceId), ("$bytes", transfer.TotalBytes), ("$chunks", transfer.TotalChunks), ("$handshake", transfer.Handshake), ("$created", transfer.CreatedAt.ToUnixTimeSeconds()), ("$expires", transfer.ExpiresAt.ToUnixTimeSeconds()), ("$state", transfer.State));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetPeerHandshakeAsync(string transferId, byte[] handshake, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "UPDATE transfers SET peer_handshake=$handshake WHERE transfer_id=$id AND peer_handshake IS NULL", ("$handshake", handshake), ("$id", transferId));
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 1) return;
        var existing = await GetTransferAsync(cancellationToken);
        if (existing is null || existing.TransferId != transferId) throw ProtocolException.NotFound("TRANSFER_NOT_FOUND");
        if (existing.PeerHandshake is null || !existing.PeerHandshake.AsSpan().SequenceEqual(handshake)) throw ProtocolException.Conflict("HANDSHAKE_ALREADY_SET");
    }

    public async Task SetBlobStateAsync(string transferId, string field, long sizeDelta, CancellationToken cancellationToken = default)
    {
        if (field is not ("has_manifest" or "has_commit")) throw new ArgumentOutOfRangeException(nameof(field));
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, $"UPDATE transfers SET {field}=1, stored_bytes=stored_bytes+$delta WHERE transfer_id=$id", ("$delta", sizeDelta), ("$id", transferId));
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) throw ProtocolException.NotFound("TRANSFER_NOT_FOUND");
    }

    public async Task UpsertChunkAsync(string transferId, int index, long size, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            long oldSize = 0;
            await using (var query = Command(connection, "SELECT size FROM chunks WHERE transfer_id=$id AND chunk_index=$index", ("$id", transferId), ("$index", index))) { query.Transaction = (SqliteTransaction)transaction; var value = await query.ExecuteScalarAsync(cancellationToken); if (value is not null) oldSize = Convert.ToInt64(value); }
            await using (var upsert = Command(connection, "INSERT INTO chunks(transfer_id,chunk_index,size) VALUES($id,$index,$size) ON CONFLICT(transfer_id,chunk_index) DO UPDATE SET size=excluded.size", ("$id", transferId), ("$index", index), ("$size", size))) { upsert.Transaction = (SqliteTransaction)transaction; await upsert.ExecuteNonQueryAsync(cancellationToken); }
            await using (var update = Command(connection, "UPDATE transfers SET stored_bytes=stored_bytes+$delta WHERE transfer_id=$id", ("$delta", size - oldSize), ("$id", transferId))) { update.Transaction = (SqliteTransaction)transaction; await update.ExecuteNonQueryAsync(cancellationToken); }
            await transaction.CommitAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<int>> GetChunkIndexesAsync(string transferId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT chunk_index FROM chunks WHERE transfer_id=$id ORDER BY chunk_index", ("$id", transferId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<int>(); while (await reader.ReadAsync(cancellationToken)) result.Add(reader.GetInt32(0)); return result;
    }

    public async Task DeleteTransferStateAsync(string transferId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "DELETE FROM transfers WHERE transfer_id=$id", ("$id", transferId));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CleanupEphemeralAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using var command = Command(connection, "DELETE FROM challenges WHERE expires_at<$now; DELETE FROM enrollments WHERE expires_at<=$now AND status='pending'; DELETE FROM active_sessions WHERE last_seen<$sessionCutoff; DELETE FROM settings WHERE key='enrollment_open_until' AND CAST(value AS INTEGER)<=$now;", ("$now", now), ("$sessionCutoff", DateTimeOffset.UtcNow.Subtract(options.SessionIdleTimeout).ToUnixTimeSeconds()));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;"; await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand(); command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return command;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    { await using var command = Command(connection, sql); await command.ExecuteNonQueryAsync(cancellationToken); }

    private static EnrollmentRecord ReadEnrollment(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), (byte[])r[3], (byte[])r[4], r.GetString(5), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(6)), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(7)), r.GetString(8), r.IsDBNull(9) ? null : (byte[])r[9], r.IsDBNull(10) ? null : (byte[])r[10]);
    private static DeviceRecord ReadDevice(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), (byte[])r[2], (byte[])r[3], (byte[])r[4], r.GetInt64(5), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(6)), r.GetBoolean(7));
    private static TransferRecord ReadTransfer(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt32(4), (byte[])r[5], r.IsDBNull(6) ? null : (byte[])r[6], DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(7)), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(8)), r.GetString(9), r.GetBoolean(10), r.GetBoolean(11), r.GetInt64(12));

    private static async Task EnsurePeerHandshakeColumnAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var query = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('transfers') WHERE name='peer_handshake'");
        if (Convert.ToInt32(await query.ExecuteScalarAsync(cancellationToken)) != 0) return;
        await ExecuteAsync(connection, "ALTER TABLE transfers ADD COLUMN peer_handshake BLOB", cancellationToken);
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS enrollments(id TEXT PRIMARY KEY,device_id TEXT NOT NULL,device_name TEXT NOT NULL,public_key BLOB NOT NULL,polling_hash BLOB NOT NULL,comparison_code TEXT NOT NULL,created_at INTEGER NOT NULL,expires_at INTEGER NOT NULL,status TEXT NOT NULL,certificate BLOB,root_signature BLOB);
        CREATE TABLE IF NOT EXISTS devices(device_id TEXT PRIMARY KEY,device_name TEXT NOT NULL,public_key BLOB NOT NULL,certificate BLOB NOT NULL,root_signature BLOB NOT NULL,serial INTEGER NOT NULL UNIQUE,issued_at INTEGER NOT NULL,revoked INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS challenges(session_id TEXT PRIMARY KEY,device_id TEXT NOT NULL,challenge BLOB NOT NULL,server_time INTEGER NOT NULL,expires_at INTEGER NOT NULL,used INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS active_sessions(device_id TEXT PRIMARY KEY,device_name TEXT NOT NULL,last_seen INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS transfers(transfer_id TEXT PRIMARY KEY,singleton INTEGER NOT NULL DEFAULT 1 UNIQUE CHECK(singleton=1),sender_device_id TEXT NOT NULL,receiver_device_id TEXT NOT NULL,total_bytes INTEGER NOT NULL,total_chunks INTEGER NOT NULL,handshake BLOB NOT NULL,peer_handshake BLOB,created_at INTEGER NOT NULL,expires_at INTEGER NOT NULL,state TEXT NOT NULL,has_manifest INTEGER NOT NULL DEFAULT 0,has_commit INTEGER NOT NULL DEFAULT 0,stored_bytes INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS chunks(transfer_id TEXT NOT NULL REFERENCES transfers(transfer_id) ON DELETE CASCADE,chunk_index INTEGER NOT NULL,size INTEGER NOT NULL,PRIMARY KEY(transfer_id,chunk_index));
        CREATE INDEX IF NOT EXISTS ix_enrollments_expires ON enrollments(expires_at);
        CREATE INDEX IF NOT EXISTS ix_challenges_expires ON challenges(expires_at);
        """;
}
