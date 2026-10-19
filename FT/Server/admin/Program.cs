using ServerTransfer.Server;
using System.Text.Json;

var arguments = args.ToList();
var statePath = TakeOption(arguments, "--state") ?? Environment.GetEnvironmentVariable("FILE_TRANSFER_STATE_DB") ?? "/var/lib/file-transfer/state.db";
var dataPath = TakeOption(arguments, "--data") ?? Environment.GetEnvironmentVariable("FILE_TRANSFER_DATA_DIR") ?? "/srv/file-transfer/data";
var options = new ServerOptions { StateDatabase = statePath, DataDirectory = dataPath };
var store = new StateStore(options);

try
{
    await store.InitializeAsync();
    if (arguments.Count < 2) return Usage();
    var group = arguments[0].ToLowerInvariant();
    var command = arguments[1].ToLowerInvariant();
    var rest = arguments.Skip(2).ToArray();
    return (group, command) switch
    {
        ("authority", "init") => await AuthorityInitAsync(rest),
        ("authority", "reset") => await AuthorityResetAsync(rest),
        ("enrollment", "list") => await EnrollmentListAsync(),
        ("enrollment", "open") => await EnrollmentOpenAsync(rest),
        ("enrollment", "close") => await EnrollmentCloseAsync(rest),
        ("enrollment", "approve") => await EnrollmentApproveAsync(rest),
        ("device", "list") => await DeviceListAsync(),
        ("device", "rename") => await DeviceRenameAsync(rest),
        ("device", "revoke") => await DeviceRevokeAsync(rest),
        ("device", "delete") => await DeviceDeleteAsync(rest),
        _ => Usage()
    };
}
catch (ProtocolException exception)
{
    Console.Error.WriteLine(exception.Code);
    return 2;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"ADMIN_FAILED: {exception.Message}");
    return 1;
}

async Task<int> AuthorityInitAsync(string[] values)
{
    RequireCount(values, 1);
    var requested = ReadBinary(values[0]);
    var existing = await store.GetRootPublicKeyAsync();
    if (existing is null) await store.SetRootPublicKeyAsync(requested, false);
    else if (!existing.AsSpan().SequenceEqual(requested)) throw ProtocolException.Conflict("AUTHORITY_ALREADY_INITIALIZED");
    Console.WriteLine("authority initialized");
    return 0;
}

async Task<int> AuthorityResetAsync(string[] values)
{
    RequireCount(values, 1);
    var events = new EventHub();
    var seats = new SeatManager(options, events, store);
    var transfers = new TransferService(store, options, events, seats);
    await transfers.DeleteAllAsync(CancellationToken.None);
    await store.ResetAuthorityAsync(ReadBinary(values[0]));
    Console.WriteLine("authority reset; devices and enrollments revoked");
    return 0;
}

async Task<int> EnrollmentListAsync()
{
    var items = (await store.ListPendingEnrollmentsAsync()).Select(item => new
    {
        enrollmentId = item.Id,
        comparisonCode = item.ComparisonCode,
        deviceId = item.DeviceId,
        deviceName = item.DeviceName,
        identityPublicKey = Base64Url.Encode(item.PublicKey),
        expiresAt = item.ExpiresAt
    });
    Console.WriteLine(JsonSerializer.Serialize(items));
    return 0;
}

async Task<int> EnrollmentOpenAsync(string[] values)
{
    RequireCount(values, 0);
    var openUntil = DateTimeOffset.UtcNow.AddMinutes(10);
    await store.SetEnrollmentWindowAsync(openUntil);
    Console.WriteLine(JsonSerializer.Serialize(new { status = "open", openUntil }));
    return 0;
}

async Task<int> EnrollmentCloseAsync(string[] values)
{
    RequireCount(values, 0);
    await store.SetEnrollmentWindowAsync(null);
    Console.WriteLine(JsonSerializer.Serialize(new { status = "closed" }));
    return 0;
}

async Task<int> EnrollmentApproveAsync(string[] values)
{
    RequireCount(values, 3);
    var certificate = ReadBinary(values[1]);
    var signature = ReadBinary(values[2]);
    var parsed = SecurityCodec.ParseCertificate(certificate);
    var root = await store.GetRootPublicKeyAsync() ?? throw ProtocolException.Conflict("AUTHORITY_NOT_INITIALIZED");
    if (!SecurityCodec.Verify(root, certificate, signature)) throw ProtocolException.Unauthorized();
    await store.ApproveEnrollmentAsync(values[0], parsed, certificate, signature);
    Console.WriteLine($"approved {parsed.DeviceId}");
    return 0;
}

async Task<int> DeviceListAsync()
{
    var online = await store.ListActiveSessionsAsync(options.SessionIdleTimeout);
    var items = (await store.ListDevicesAsync()).Select(item => new
    {
        deviceId = item.DeviceId,
        status = item.Revoked ? "revoked" : online.ContainsKey(item.DeviceId) ? "online" : "offline",
        deviceName = item.DeviceName,
        issuedAt = item.IssuedAt
    });
    Console.WriteLine(JsonSerializer.Serialize(items));
    return 0;
}

async Task<int> DeviceRenameAsync(string[] values)
{
    RequireCount(values, 2);
    await store.RenameDeviceAsync(values[0], ReadText(values[1]));
    Console.WriteLine("device renamed");
    return 0;
}

async Task<int> DeviceRevokeAsync(string[] values)
{
    RequireCount(values, 1);
    await store.RevokeDeviceAsync(values[0]);
    var events = new EventHub();
    var seats = new SeatManager(options, events, store);
    var transfers = new TransferService(store, options, events, seats);
    await transfers.DeleteForDeviceAsync(values[0], CancellationToken.None);
    await store.DeleteActiveSessionAsync(values[0]);
    Console.WriteLine("device revoked and related transfer deleted");
    return 0;
}

async Task<int> DeviceDeleteAsync(string[] values)
{
    RequireCount(values, 1);
    AuthenticationService.ValidateDeviceId(values[0]);
    var device = await store.GetDeviceAsync(values[0]);
    if (device is { Revoked: false }) throw ProtocolException.Conflict("DEVICE_NOT_REVOKED");
    var events = new EventHub();
    var seats = new SeatManager(options, events, store);
    var transfers = new TransferService(store, options, events, seats);
    await transfers.DeleteForDeviceAsync(values[0], CancellationToken.None);
    await store.DeleteRevokedDeviceAsync(values[0]);
    Console.WriteLine("device and related records permanently deleted");
    return 0;
}

static byte[] ReadBinary(string path)
{
    if (path.StartsWith("base64:", StringComparison.Ordinal)) return Base64Url.Decode(path[7..]);
    var bytes = File.ReadAllBytes(path);
    if (bytes.Length > 0 && bytes.All(value => value is >= 0x20 and <= 0x7e))
    {
        var text = System.Text.Encoding.ASCII.GetString(bytes).Trim();
        try { return Base64Url.Decode(text); } catch (ProtocolException) { }
    }
    return bytes;
}

static string ReadText(string value)
{
    if (!value.StartsWith("base64:", StringComparison.Ordinal)) return value;
    try { return new System.Text.UTF8Encoding(false, true).GetString(Base64Url.Decode(value[7..])); }
    catch (System.Text.DecoderFallbackException) { throw ProtocolException.BadRequest("INVALID_DEVICE_NAME"); }
}

static string? TakeOption(List<string> values, string name)
{
    var index = values.IndexOf(name);
    if (index < 0) return null;
    if (index + 1 >= values.Count) throw ProtocolException.BadRequest("MISSING_OPTION_VALUE");
    var value = values[index + 1]; values.RemoveRange(index, 2); return value;
}

static void RequireCount(string[] values, int expected)
{
    if (values.Length != expected) throw ProtocolException.BadRequest("INVALID_ARGUMENTS");
}

static int Usage()
{
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] authority init ROOT_SPKI");
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] authority reset NEW_ROOT_SPKI");
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] enrollment list");
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] enrollment open");
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] enrollment close");
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] enrollment approve ID CERTIFICATE ROOT_SIGNATURE");
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] device list");
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] device rename DEVICE_ID NAME");
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] device revoke DEVICE_ID");
    Console.Error.WriteLine("server-transfer-admin [--state PATH] [--data PATH] device delete DEVICE_ID");
    return 64;
}
