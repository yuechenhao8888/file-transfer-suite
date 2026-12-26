using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FT.Windows.Core;
using FT.Windows.Localization;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Platform;
using FT.Windows.Core.Storage;
using FT.Windows.Core.Transports;
using FT.Windows.Core.Transports.Server;
using FT.Windows.Core.Transports.TrustedLan;
using FT.Windows.Core.Transports.WifiDirect;
using FT.Windows.ViewModels;

namespace FT.Windows.Tests;

internal static class Program
{
    private static readonly List<string> CreatedCngKeys = [];

    private static async Task<int> Main()
    {
        var workRoot = Path.Combine(AppContext.BaseDirectory, $"ft-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);
        try
        {
            Console.WriteLine("=== [1/3] Running Unit & Security Tests ===");
            RunUnitAndSecurityTests(workRoot);
            await RunM2RegressionTestsAsync(workRoot);

            Console.WriteLine("=== [2/3] Running Trusted LAN v2 Offline Dual-Instance E2E ===");
            await RunTrustedLanE2ETestsAsync(workRoot);

            Console.WriteLine("=== [3/3] Running ServerTransport Loopback E2E with workspace server/ ===");
            await RunServerE2ETestsAsync(workRoot);

            Console.WriteLine("ALL TESTS PASSED!");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"TEST FAILED: {exception}");
            return 1;
        }
        finally
        {
            var cng = new CngIdentityKeyProvider();
            foreach (var keyName in CreatedCngKeys)
            {
                try { cng.DeleteKey(keyName); } catch { }
            }
            try
            {
                if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
            }
            catch { }
        }
    }

    private static void TestLocalization()
    {
        var loc = Loc.Current;
        var startupLanguage = loc.IsChinese;
        var sent = new TransferCompletedEvent(TransferDirection.Send, "test", true, NoticeCode.Sent, [], []);
        var failed = sent with { Succeeded = false, Message = new Notice(NoticeCode.SystemError, "取消.txt") };
        Assert(sent.State == TransferItemState.Completed && failed.State == TransferItemState.Failed, "A file name must not determine a transfer result.");
        foreach (var code in new[] { NoticeCode.SendCancelled, NoticeCode.ReceiveCancelled, NoticeCode.TransferCancelled })
            Assert((failed with { Message = code }).State == TransferItemState.Cancelled, "Missing cancellation state.");

        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var code in Enum.GetValues<NoticeCode>())
            {
                if (code == NoticeCode.None) continue;
                var notice = new Notice(code, "sample");
                var text = loc.Describe(notice);
                Assert(!string.IsNullOrEmpty(text) && text != notice.ToString(), $"Missing translation for {code}.");
            }
            Assert(loc.Describe(new Notice(NoticeCode.TrustedWifi, "家里 {0}")).Contains("家里 {0}"), "Network name changed.");
            Assert(loc.Describe(Notice.FromError(new ApiException("UNKNOWN_TEST", 500))).Contains("UNKNOWN_TEST"), "Lost server error code.");
            Assert(loc.NetworkDetails("未知", "ap").Contains(loc.IsChinese ? "未知" : "Unknown"), "Missing localized network fallback.");
            Assert(loc.Added(1) == (loc.IsChinese ? "已添加 1 个项目" : "Added 1 item"), "Incorrect singular count.");
            Assert(loc.Added(2) == (loc.IsChinese ? "已添加 2 个项目" : "Added 2 items"), "Incorrect plural count.");
            loc.Toggle();
        }
        Assert(loc.IsChinese == startupLanguage, "Language round trip failed.");
        Console.WriteLine("  [PASS] Localized notices, counts and completion states.");
    }

    private static void RunUnitAndSecurityTests(string workRoot)
    {
        TestLocalization();
        var sampleBytes = Encoding.ASCII.GetBytes("123456789");
        Assert(Crc32.Compute(sampleBytes) == 0xCBF43926u, "CRC32 standard vector mismatch.");

        var selfPath = Environment.ProcessPath!;
        var validRule = FirewallAccessService.RuleName(selfPath);
        Assert(FirewallAccessService.ValidateHelperArguments(["--configure-firewall", selfPath, validRule], selfPath, out var outProg, out var outRule), "Valid firewall helper args should pass.");
        Assert(string.Equals(outProg, Path.GetFullPath(selfPath), StringComparison.OrdinalIgnoreCase), "Resolved program path mismatch.");
        Assert(outRule == validRule, "Resolved rule name mismatch.");
        var directRule = FirewallAccessService.RuleName(selfPath, wifiDirect: true);
        Assert(directRule != validRule && FirewallAccessService.ValidateHelperArguments(["--configure-firewall", selfPath, directRule], selfPath, out _, out _), "Direct must have a separate validated rule.");
        Assert(!FirewallAccessService.ValidateHelperArguments(["--configure-firewall", Path.Combine(workRoot, "other.exe"), directRule], selfPath, out _, out _), "Direct must validate the executable path.");
        Assert(!FirewallAccessService.ValidateHelperArguments(["--configure-firewall", Path.Combine(workRoot, "evil.exe"), validRule], selfPath, out _, out _), "External path injection must be rejected.");
        Assert(!FirewallAccessService.ValidateHelperArguments(["--configure-firewall", selfPath, "ArbitraryRule"], selfPath, out _, out _), "Arbitrary rule name must be rejected.");
        Assert(!FirewallAccessService.ValidateHelperArguments(["--configure-firewall", selfPath], selfPath, out _, out _), "Missing argument count must be rejected.");
        Assert(!FirewallAccessService.ValidateHelperArguments(["--configure-firewall", selfPath + "\\..\\evil.exe", validRule], selfPath, out _, out _), "Traversal path must be rejected.");

        var freshStore = new UnifiedSettingsStore(Path.Combine(workRoot, "fresh", "settings.json"));
        var fresh = freshStore.Load();
        Assert(fresh.Server.ServerUrl == "", "Default ServerUrl must be empty.");
        Assert(fresh.Server.ServerSpkiSha256 == "", "Default ServerSpkiSha256 must be empty.");
        Assert(!fresh.Server.HasEndpointConfig, "Fresh settings must not claim endpoint config.");

        var legacyPath = Path.Combine(workRoot, "legacy", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
        var legacyJson = """
            {
              "server": {
                "serverUrl": "https://example.invalid:8443",
                "serverSpkiSha256": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
                "deviceName": "MigratedPC",
                "inboxPath": "__INBOX__",
                "identityKeyName": "ServerTransferDevice-1234",
                "deviceId": "0123456789abcdef0123456789abcdef",
                "certificate": "Y2VydA",
                "rootSignature": "c2ln",
                "rootPublicKey": "cm9vdA"
              },
              "lan": {
                "trustedNetworks": [
                  { "key": "abc123", "name": "HomeWifi", "ssid": "HomeWifi", "bssid": "AA:BB:CC:DD:EE:FF", "gateway": "10.0.0.1", "addedAt": "2026-01-01T00:00:00+00:00" }
                ]
              },
              "direct": {
                "deviceId": "fedcba9876543210fedcba9876543210",
                "knownDevices": [
                  { "deviceId": "11111111111111112222222222222222", "deviceName": "OldPhone", "lastSeen": "2026-01-02T00:00:00+00:00" }
                ]
              }
            }
            """.Replace("__INBOX__", Path.Combine(workRoot, "migrated-inbox").Replace("\\", "\\\\"));
        File.WriteAllText(legacyPath, legacyJson);
        var migratedStore = new UnifiedSettingsStore(legacyPath);
        var migrated = migratedStore.Load();
        Assert(migrated.SchemaVersion == AppSettings.CurrentSchemaVersion, "Migrated schemaVersion must be 2.");
        Assert(migrated.DeviceName == "MigratedPC", "Migrated deviceName mismatch.");
        Assert(migrated.IdentityKeyName == "ServerTransferDevice-1234", "Migrated identityKeyName mismatch.");
        Assert(migrated.Server.DeviceId == "0123456789abcdef0123456789abcdef", "Migrated server deviceId mismatch.");
        Assert(migrated.Server.Certificate == "Y2VydA", "Migrated certificate mismatch.");
        Assert(migrated.Server.RootSignature == "c2ln", "Migrated rootSignature mismatch.");
        Assert(migrated.Server.RootPublicKey == "cm9vdA", "Migrated rootPublicKey mismatch.");
        Assert(migrated.TrustedNetworks.Count == 1 && migrated.TrustedNetworks[0].Name == "HomeWifi", "Migrated trustedNetworks mismatch.");
        Assert(migrated.DirectDeviceId == "fedcba9876543210fedcba9876543210", "Migrated directDeviceId mismatch.");
        Assert(migrated.DirectKnownDevices.Count == 1 && migrated.DirectKnownDevices[0].DeviceName == "OldPhone", "Migrated directKnownDevices mismatch.");

        var planRoot = Path.Combine(workRoot, "planner");
        var realDir = Path.Combine(planRoot, "real");
        var linkTarget = Path.Combine(planRoot, "target");
        Directory.CreateDirectory(realDir);
        Directory.CreateDirectory(linkTarget);
        File.WriteAllText(Path.Combine(linkTarget, "secret.txt"), "nope");
        var junctionPath = Path.Combine(realDir, "junction");
        CreateJunction(junctionPath, linkTarget);
        try { AssertThrows<InvalidOperationException>(() => FilePlanner.BuildFiles([realDir]), "FilePlanner must reject junctions/reparse points."); }
        finally { Directory.Delete(junctionPath); }

        AssertThrows<InvalidDataException>(() => FilePlanner.SafeDestination(planRoot, "../escape.txt"), "Traversal ../ must be rejected.");
        AssertThrows<InvalidDataException>(() => FilePlanner.SafeDestination(planRoot, "a/../../escape.txt"), "Nested traversal must be rejected.");
        AssertThrows<InvalidDataException>(() => FilePlanner.SafeDestination(planRoot, "/abs.txt"), "Absolute slash path must be rejected.");
        AssertThrows<InvalidDataException>(() => FilePlanner.SafeDestination(planRoot, "C:\\Windows\\win.ini"), "Drive-rooted path must be rejected.");
        Assert(FilePlanner.BuildText(new string('A', 200 * 1024)).Manifest.TotalBytes == 200 * 1024, "200 KiB text must be allowed.");
        Assert(FilePlanner.BuildText(new string('B', 2 * 1024 * 1024)).Manifest.TotalBytes == 2 * 1024 * 1024, "2 MiB text must be allowed.");
        AssertThrows<InvalidOperationException>(() => FilePlanner.BuildText(new string('A', 2 * 1024 * 1024 + 1)), "Over 2 MiB text must be rejected.");
        AssertThrows<InvalidDataException>(() => FilePlanner.DecodeStrictUtf8([0xFF, 0xFE]), "Invalid UTF-8 bytes must be rejected.");

        var cng = new CngIdentityKeyProvider();
        var testKey = cng.EnsureKey(null);
        CreatedCngKeys.Add(testKey);
        Assert(cng.IsAvailable(testKey), "CNG key should be available.");
        var pub = cng.ExportPublicKey(testKey);
        var msg = Encoding.UTF8.GetBytes("ft-cng-self-test");
        var sig = cng.Sign(testKey, msg);
        Assert(sig.Length == 64 && CryptoCodec.Verify(pub, msg, sig), "CNG P-256 sign/verify failed.");

        var staleInbox = Path.Combine(workRoot, "stale-inbox");
        var staleDir = Path.Combine(staleInbox, ".ft-staging-0123456789abcdef0123456789abcdef.part");
        Directory.CreateDirectory(staleDir);
        File.WriteAllText(Path.Combine(staleDir, "partial.bin"), "garbage");
        StagingSink.CleanupStale(staleInbox);
        Assert(File.ReadAllText(Path.Combine(staleDir, "partial.bin")) == "garbage", "An unmarked user directory must be preserved.");

        Console.WriteLine("  [PASS] Unit & Security tests passed.");
    }

    private static async Task RunM2RegressionTestsAsync(string root)
    {
        TestStaging(root);
        TestOfflineSize(root);
        await TestFrameLimitsAsync();
        var store = new UnifiedSettingsStore(Path.Combine(root, "m2", "settings.json"));
        store.Update(s => s.InboxPath = Path.Combine(root, "m2", "inbox"));
        using var wifi = new DummyWifiProvider { Current = new("wifi", "Test", "Test", "", "", Guid.NewGuid()) };
        var identity = new CngIdentityKeyProvider();
        store.Update(s =>
        {
            s.DirectKnownDevices.Add(new(Guid.NewGuid().ToString("N"), "Peer", DateTimeOffset.UtcNow));
            s.TrustedLanPeers.Add(new(Guid.NewGuid().ToString("N"), "Peer", "AQ", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        });
        var settings = new SettingsViewModel(store, identity, wifi)
        {
            DeviceName = "Unsaved", InboxPath = "Draft", ServerUrl = "https://example.invalid", ServerSpkiSha256 = "draft"
        };
        var snapshot = File.ReadAllText(store.FilePath);
        var reads = wifi.Reads;
        var originalWifi = settings.CurrentWifiText;
        Loc.Current.Toggle();
        settings.RefreshLanguage();
        Assert(settings.CurrentWifiText != originalWifi && settings.CurrentWifiText.Contains("Test"), "Wi-Fi detail did not update.");
        Assert(reads == wifi.Reads && snapshot == File.ReadAllText(store.FilePath), "Switching language reloaded Wi-Fi or changed settings.");
        Loc.Current.Toggle();
        settings.RefreshLanguage();
        settings.TrustCurrentWifiCommand.Execute(null);
        Assert(settings.IsCurrentWifiTrusted, "Trust action did not refresh current network.");
        settings.RemoveTrustedWifiCommand.Execute(settings.TrustedNetworks.Single());
        settings.RemoveTrustedLanPeerCommand.Execute(settings.TrustedLanPeers.Single());
        settings.RemoveDirectKnownDeviceCommand.Execute(settings.DirectKnownDevices.Single());
        Assert(!settings.IsCurrentWifiTrusted && settings.TrustedNetworks.Count + settings.TrustedLanPeers.Count + settings.DirectKnownDevices.Count == 0, "Trust lists did not refresh.");
        Assert(settings.DeviceName == "Unsaved" && settings.InboxPath == "Draft" && settings.ServerUrl == "https://example.invalid" && settings.ServerSpkiSha256 == "draft", "List action overwrote unsaved form.");
        Console.WriteLine("  [PASS] Settings drafts and trust lists.");

        await using var server = new ServerTransport(store, identity);
        using var signal = new SemaphoreSlim(0, 1);
        Task CheckTerminal(int status, string code) => server.WaitForCompletedTerminalAsync(
            (_, _) => Task.FromException<TransferResponse>(new ApiException(code, status)), "test", signal, CancellationToken.None);
        await CheckTerminal(410, "TRANSFER_COMPLETED");
        foreach (var (status, code) in new[] { (404, "TRANSFER_NOT_FOUND"), (404, "TRANSFER_COMPLETED"), (410, "TRANSFER_EXPIRED"), (410, "TRANSFER_DELETED"), (410, "TRANSFER_REPLACED") })
        {
            try { await CheckTerminal(status, code); }
            catch (ApiException ex) when (ex.StatusCode == status && ex.Code == code) { continue; }
            throw new InvalidOperationException($"Unexpected success: {status} {code}");
        }
        Console.WriteLine("  [PASS] Only 410 TRANSFER_COMPLETED confirms completion.");
        await TestNetworkChangesAsync(store, identity);
        await TestDirectLifecycleAsync(store, root);
    }

    private static void TestStaging(string root)
    {
        var inbox = Path.Combine(root, "rollback");
        using (var sink = new StagingSink(inbox, "active"))
        {
            var userFile = Path.Combine(inbox, "a.txt");
            File.WriteAllText(userFile, "existing");
            var stagedFile = Path.Combine(sink.StagingRoot, "a.txt");
            File.WriteAllText(stagedFile, "new");
            Directory.CreateDirectory(Path.Combine(sink.StagingRoot, "folder"));
            var marker = Directory.GetFiles(Directory.GetParent(sink.StagingRoot)!.FullName).Single();
            AssertThrows<IOException>(() => File.OpenRead(marker).Dispose(), "Staging marker must be locked.");
            StagingSink.CleanupStale(inbox);
            Assert(File.Exists(stagedFile), "Cleanup deleted a live transfer.");
            AssertThrows<InvalidDataException>(() => sink.FinalizeToInbox(["a.txt", "folder", "missing"]), "Missing last item should roll back the batch.");
            Assert(File.ReadAllText(userFile) == "existing" && File.ReadAllText(stagedFile) == "new" && !File.Exists(Path.Combine(inbox, "a (1).txt")), "Rollback damaged the existing or renamed file.");
            Assert(Directory.Exists(Path.Combine(sink.StagingRoot, "folder")) && !Directory.Exists(Path.Combine(inbox, "folder")), "Directory was not rolled back.");
        }
        Assert(!Directory.EnumerateDirectories(inbox, "*.part").Any(), "Dispose left a staging directory.");
        var stale = Path.Combine(inbox, ".ft-staging-stale.part");
        var invalid = Path.Combine(inbox, ".ft-staging-unrelated.part");
        foreach (var path in new[] { stale, invalid })
        {
            Directory.CreateDirectory(Path.Combine(path, "data"));
            File.WriteAllText(Path.Combine(path, ".ft-owner.lock"), path == stale ? "FT.Windows.Staging.v1" : "unrelated");
        }
        StagingSink.CleanupStale(inbox);
        Assert(!Directory.Exists(stale) && Directory.Exists(Path.Combine(invalid, "data")), "Cleanup did not verify marker ownership.");
        Console.WriteLine("  [PASS] Staging lock, marker, user files and multi-item rollback.");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint code,
        IntPtr input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    private static void TestOfflineSize(string root)
    {
        var path = Path.Combine(root, "sparse.bin");
        using (var file = File.Create(path))
        {
            Assert(DeviceIoControl(file.SafeFileHandle, 0x900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero), "Sparse test file creation failed.");
            file.SetLength(20L * 1024 * 1024 * 1024 + 1);
        }
        AssertThrows<InvalidOperationException>(() => FilePlanner.BuildFiles([path], TransferMode.Server), "Server accepted >20 GiB.");
        foreach (var mode in new[] { TransferMode.TrustedLan, TransferMode.WifiDirect })
        {
            var plan = FilePlanner.BuildFiles([path], mode);
            Assert(plan.Chunks.Count == 2561 && plan.Chunks[^1].Length == 1, "Offline chunk planning mismatch.");
            FilePlanner.ValidateManifest(plan.Manifest, mode);
            AssertThrows<InvalidDataException>(() => FilePlanner.ValidateManifest(plan.Manifest, TransferMode.Server), "Server accepted oversized manifest.");
        }
        File.Delete(path);
        Console.WriteLine("  [PASS] 20 GiB + 1 sparse file, offline planning and server limits.");
    }

    private static async Task TestFrameLimitsAsync()
    {
        var text = new string('\u0001', 2 * 1024 * 1024);
        var crc = Crc32.Compute(FilePlanner.BuildText(text).MessageBytes!);
        const int cap = 13 * 1024 * 1024;
        Assert(LanProtocol.MaxFrameLength == cap && DirectProtocol.MaxFrameLength == cap, "Offline caps differ.");
        using var stream = new MemoryStream();
        await LanProtocol.WriteJsonAsync(stream, LanFrameType.Text, new LanTextMessage("pair", "session", text, crc), default);
        Assert(stream.Length > 12 * 1024 * 1024 && stream.Length <= cap + 5, "Worst-case LAN frame size mismatch.");
        stream.Position = 0;
        var lan = await LanProtocol.ReadFrameAsync(stream, default);
        Assert(LanProtocol.Deserialize<LanTextMessage>(lan.Payload).Text == text, "LAN text was altered.");
        stream.SetLength(0);
        await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Text, new DirectTextMessage("pair", "link", text, crc, "tag"), default);
        Assert(stream.Length > 12 * 1024 * 1024 && stream.Length <= cap + 5, "Worst-case Direct frame size mismatch.");
        stream.Position = 0;
        var direct = await DirectProtocol.ReadFrameAsync(stream, default);
        Assert(DirectProtocol.Deserialize<DirectTextMessage>(direct.Payload).Text == text, "Direct text was altered.");
        var oversized = new TransferManifest(1, [new string('x', cap)], [], 0, 0);
        foreach (var mode in new[] { TransferMode.TrustedLan, TransferMode.WifiDirect })
        {
            stream.SetLength(0);
            try
            {
                if (mode == TransferMode.TrustedLan)
                    await LanProtocol.WriteJsonAsync(stream, LanFrameType.TransferOffer, new LanTransferOffer("p", "s", "id", oversized), default);
                else
                    await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.TransferOffer, new DirectTransferOffer("p", "l", "id", oversized, "tag"), default);
            }
            catch (TransportException) when (stream.Length == 0) { continue; }
            throw new InvalidOperationException("Oversized offer must fail before writing its header.");
        }
        Console.WriteLine("  [PASS] Worst-case UTF-8 text and actual serialized Offer limits.");
    }

    private static TransferManifest UncreatableManifest()
    {
        var name = new string('a', 256);
        return new(1, [name], [new(name, "file", 0, 0, 0, DateTimeOffset.UtcNow)], 0, 0);
    }

    private static async Task TestNetworkChangesAsync(UnifiedSettingsStore store, CngIdentityKeyProvider identity)
    {
        using var wifi = new DummyWifiProvider();
        store.Update(s =>
        {
            s.IdentityKeyName = CreatedCngKeys.First();
            s.TrustedNetworks.Add(new("trusted", "Test", "Test", "", "", DateTimeOffset.UtcNow));
        });
        var options = new TrustedLanOptions
        {
            BindAddress = IPAddress.Loopback, DiscoveryPort = GetFreeUdpPort(),
            SkipFirewallCheck = true, UseLoopbackDiscovery = true
        };
        await using var lan = new TrustedLanTransport(store, identity, wifi, options);
        await lan.StartAsync(default);
        Assert(lan.State == ConnectionState.Error, "Expected disconnected Wi-Fi.");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lan.ConnectionStateChanged += (state, _) => { if (state == ConnectionState.WaitingForPeer) ready.TrySetResult(); };
        wifi.Current = new("trusted", "Test", "Test", "", "", Guid.NewGuid());
        for (var i = 0; i < 10; i++) wifi.Notify();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(wifi.Reads == 2 && lan.ListenPort != 0, "Obsolete Wi-Fi events were not coalesced.");
        wifi.Notify();
        await lan.StopAsync();
        await Task.Delay(650);
        Assert(wifi.Reads == 2 && lan.State == ConnectionState.Disconnected, "Pending network event restarted a stopped listener.");
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, options.DiscoveryPort));
        Console.WriteLine("  [PASS] LAN network burst, pending change cancellation and socket release.");
    }

    private static async Task TestDirectLifecycleAsync(UnifiedSettingsStore store, string root)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        await using var direct = new WifiDirectTransport(store);
        var vm = new TransferViewModel(direct, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(WifiDirectTransport);
        var pairType = type.GetNestedType("DirectPairSession", BindingFlags.NonPublic)!;
        var pair = Activator.CreateInstance(pairType, "pair", "link", "peer", "Test", "token", IPAddress.Loopback, port)!;
        type.GetField("_settings", flags)!.SetValue(direct, store.Load());
        type.GetField("_pair", flags)!.SetValue(direct, pair);
        type.GetMethod("SetState", flags)!.Invoke(direct, [ConnectionState.Connected, new Notice(NoticeCode.DirectConnected, "Test")]);
        var offerTag = DirectPairAuthentication.Tag(DirectPairAuthentication.SharedSecret, "offer", "pair", "link", "test");
        var offer = new DirectTransferOffer("pair", "link", "test", UncreatableManifest(), offerTag);
        var accepted = await (Task<bool>)type.GetMethod("HandleOfferAsync", flags)!.Invoke(direct, [offer, ct])!;
        Assert(!accepted && !Directory.EnumerateDirectories(store.Load().InboxPath, "*.part").Any(), "Direct preallocation left staging behind.");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try { await direct.SendFilesAsync([Path.Combine(root, "absent.bin")], ct); }
            catch (FileNotFoundException) when (!direct.IsTransferring) { continue; }
            throw new InvalidOperationException("Failed planning left Direct busy.");
        }
        foreach (var edit in new[] { true, false })
        {
            vm.MessageText = "snapshot";
            var send = (Task)typeof(TransferViewModel).GetMethod("SendTextAsync", flags)!.Invoke(vm, null)!;
            using var client = await listener.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            var request = await DirectProtocol.ReadFrameAsync(stream, ct);
            Assert(DirectProtocol.Deserialize<DirectTextMessage>(request.Payload).Text == "snapshot", "Unexpected draft.");
            var title = vm.ModeTitle;
            var status = vm.UnifiedStatusText;
            Loc.Current.Toggle();
            vm.RefreshLanguage();
            Assert(vm.ModeTitle == title && vm.UnifiedStatusText != status && vm.MessageText == "snapshot", "Language switch changed the draft or failed to update connection status.");
            Loc.Current.Toggle();
            vm.RefreshLanguage();
            if (edit) vm.MessageText = "next";
            await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new DirectProtocolReply(true), ct);
            await send.WaitAsync(ct);
            Assert(vm.MessageText == (edit ? "next" : ""), "Sending did not preserve the current draft.");
        }
        vm.Detach();
        var heartbeat = (Task)type.GetMethod("HeartbeatLoopAsync", flags)!.Invoke(direct, [pair, ct])!;
        type.GetField("_heartbeatTask", flags)!.SetValue(direct, heartbeat);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            Assert((await DirectProtocol.ReadFrameAsync(stream, ct)).Type == DirectFrameType.Ping, "Expected Direct ping.");
            await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new DirectProtocolReply(false), ct);
        }
        await heartbeat.WaitAsync(ct);
        Assert(direct.ConnectedPeer is null && direct.State == ConnectionState.WaitingForPeer, "Heartbeat failed to release link.");
        Console.WriteLine("  [PASS] Direct planning failures, in-flight draft edits and heartbeat cleanup.");
    }

    private static async Task RunTrustedLanE2ETestsAsync(string workRoot)
    {
        var lanRoot = Path.Combine(workRoot, "lan");
        var storeA = new UnifiedSettingsStore(Path.Combine(lanRoot, "a", "settings.json"));
        var storeB = new UnifiedSettingsStore(Path.Combine(lanRoot, "b", "settings.json"));
        var inboxA = Path.Combine(lanRoot, "a", "inbox");
        var inboxB = Path.Combine(lanRoot, "b", "inbox");
        Directory.CreateDirectory(inboxA);
        Directory.CreateDirectory(inboxB);

        var cng = new CngIdentityKeyProvider();
        var keyA = cng.EnsureKey(null);
        var keyB = cng.EnsureKey(null);
        CreatedCngKeys.Add(keyA);
        CreatedCngKeys.Add(keyB);
        storeA.Update(s => { s.DeviceName = "WinPeer-A"; s.InboxPath = inboxA; s.IdentityKeyName = keyA; });
        storeB.Update(s => { s.DeviceName = "WinPeer-B"; s.InboxPath = inboxB; s.IdentityKeyName = keyB; });

        var portA = GetFreeUdpPort();
        var portB = GetFreeUdpPort();
        while (portB == portA) portB = GetFreeUdpPort();

        var optA = new TrustedLanOptions
        {
            DiscoveryPort = portA,
            BindAddress = IPAddress.Loopback,
            SkipFirewallCheck = true,
            SkipWifiTrustCheck = true,
            UseLoopbackDiscovery = true,
            LoopbackDiscoveryPorts = [portB],
            PairConfirmationTimeout = TimeSpan.FromSeconds(15),
            IgnoreDuration = TimeSpan.FromSeconds(30)
        };
        var optB = new TrustedLanOptions
        {
            DiscoveryPort = portB,
            BindAddress = IPAddress.Loopback,
            SkipFirewallCheck = true,
            SkipWifiTrustCheck = true,
            UseLoopbackDiscovery = true,
            LoopbackDiscoveryPorts = [portA],
            PairConfirmationTimeout = TimeSpan.FromSeconds(15),
            IgnoreDuration = TimeSpan.FromSeconds(30)
        };

        using var wifi = new DummyWifiProvider();

        await using (var transportA = new TrustedLanTransport(storeA, cng, wifi, optA))
        await using (var transportB = new TrustedLanTransport(storeB, cng, wifi, optB))
        {
            var confirmA = new TaskCompletionSource<PairConfirmationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmB = new TaskCompletionSource<PairConfirmationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connectedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connectedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            transportA.PairConfirmationRequired += req => confirmA.TrySetResult(req);
            transportB.PairConfirmationRequired += req => confirmB.TrySetResult(req);
            transportA.ConnectionStateChanged += (state, _) => { if (state == ConnectionState.Connected) connectedA.TrySetResult(); };
            transportB.ConnectionStateChanged += (state, _) => { if (state == ConnectionState.Connected) connectedB.TrySetResult(); };

            await transportA.StartAsync(CancellationToken.None);
            await transportB.StartAsync(CancellationToken.None);

            var reqA = await confirmA.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var reqB = await confirmB.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert(reqA.ConfirmationCode.Length == 6 && reqA.ConfirmationCode == reqB.ConfirmationCode, "Both sides must display identical 6-digit pairing code.");

            await transportA.RespondToPairConfirmationAsync(reqA.RequestId, true);
            await transportB.RespondToPairConfirmationAsync(reqB.RequestId, true);
            await Task.WhenAll(connectedA.Task, connectedB.Task).WaitAsync(TimeSpan.FromSeconds(10));
            Assert(storeA.Load().TrustedLanPeers.Count == 1 && storeB.Load().TrustedLanPeers.Count == 1, "Confirmed peers must be persisted in TrustedLanPeers.");

            var invalidPlan = UncreatableManifest();
            var pair = typeof(TrustedLanTransport).GetField("_pair", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transportA)!;
            var pairId = (string)pair.GetType().GetProperty("PairId")!.GetValue(pair)!;
            var token = (string)pair.GetType().GetProperty("SessionToken")!.GetValue(pair)!;
            using (var attempt = new TcpClient())
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await attempt.ConnectAsync(IPAddress.Loopback, transportB.ListenPort, timeout.Token);
                var stream = attempt.GetStream();
                await LanProtocol.WriteJsonAsync(stream, LanFrameType.TransferOffer, new LanTransferOffer(pairId, token, "test", invalidPlan), timeout.Token);
                var reply = await LanProtocol.ReadFrameAsync(stream, timeout.Token);
                Assert(!LanProtocol.Deserialize<LanProtocolReply>(reply.Payload).Accepted && !Directory.EnumerateDirectories(inboxB, "*.part").Any(), "LAN preallocation left staging behind.");
            }

            var receivedTextTcs = new TaskCompletionSource<ReceivedTextEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<ReceivedTextEvent> lanTextHandler = ev => receivedTextTcs.TrySetResult(ev);
            transportB.TextReceived += lanTextHandler;
            await transportA.SendTextAsync("你好 LAN v2 🚀", CancellationToken.None);
            var receivedText = await receivedTextTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(receivedText.Text == "你好 LAN v2 🚀", "Trusted LAN text mismatch.");
            transportB.TextReceived -= lanTextHandler;

            var longLanText = BuildMultilineLongText(200 * 1024);
            var receivedLongLanTcs = new TaskCompletionSource<ReceivedTextEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<ReceivedTextEvent> lanLongHandler = ev => receivedLongLanTcs.TrySetResult(ev);
            transportB.TextReceived += lanLongHandler;
            await transportA.SendTextAsync(longLanText, CancellationToken.None);
            var receivedLongLan = await receivedLongLanTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert(string.Equals(receivedLongLan.Text, longLanText, StringComparison.Ordinal), "Trusted LAN 200 KiB multiline text mismatch.");
            transportB.TextReceived -= lanLongHandler;

            var srcDir = Path.Combine(lanRoot, "src");
            var nested = Path.Combine(srcDir, "bundle", "sub");
            Directory.CreateDirectory(nested);
            var bigFile = Path.Combine(srcDir, "big.bin");
            var bigBytes = CreateDeterministicFile(bigFile, 9 * 1024 * 1024 + 13579);
            var nestedFile = Path.Combine(nested, "note.txt");
            File.WriteAllText(nestedFile, "nested-lan-payload");
            File.WriteAllText(Path.Combine(inboxB, "big.bin"), "pre-existing-content");

            var recvDone = new TaskCompletionSource<TransferCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            transportB.TransferCompleted += ev => recvDone.TrySetResult(ev);
            await transportA.SendFilesAsync([bigFile, Path.Combine(srcDir, "bundle")], CancellationToken.None);
            var done = await recvDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert(done.Succeeded, $"LAN transfer failed: {done.Message}");
            var renamedBig = done.FinalizedItems.First(i => i.OriginalTopLevel == "big.bin").ActualPath;
            Assert(Path.GetFileName(renamedBig) == "big (1).bin", $"Expected big (1).bin, got {renamedBig}");
            Assert(File.ReadAllText(Path.Combine(inboxB, "big.bin")) == "pre-existing-content", "Original file must never be overwritten.");
            Assert(SHA256.HashData(File.ReadAllBytes(renamedBig)).AsSpan().SequenceEqual(SHA256.HashData(bigBytes)), "LAN big file content mismatch.");
            var resolvedNested = StagingSink.ResolveActualPath("bundle/sub/note.txt", done.FinalizedItems);
            Assert(File.ReadAllText(resolvedNested) == "nested-lan-payload", "LAN nested file mismatch.");

            await TestOversizedFrameAttackAsync(transportB.ListenPort);
            await TestForgedSignatureAttackAsync(transportB.ListenPort);

            Console.WriteLine("  [PASS] Trusted LAN v2 first-pair TOFU, 9 MiB file/folder/text, auto-rename, oversized frame & forged signature attacks.");
        }

        await using (var transportA2 = new TrustedLanTransport(storeA, cng, wifi, optA))
        await using (var transportB2 = new TrustedLanTransport(storeB, cng, wifi, optB))
        {
            var prompted = false;
            var connectedA2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connectedB2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transportA2.PairConfirmationRequired += _ => prompted = true;
            transportB2.PairConfirmationRequired += _ => prompted = true;
            transportA2.ConnectionStateChanged += (state, _) => { if (state == ConnectionState.Connected) connectedA2.TrySetResult(); };
            transportB2.ConnectionStateChanged += (state, _) => { if (state == ConnectionState.Connected) connectedB2.TrySetResult(); };

            await transportA2.StartAsync(CancellationToken.None);
            await transportB2.StartAsync(CancellationToken.None);
            await Task.WhenAll(connectedA2.Task, connectedB2.Task).WaitAsync(TimeSpan.FromSeconds(10));
            Assert(!prompted, "Trusted peer reconnect must NOT show confirmation dialog.");
            Console.WriteLine("  [PASS] Trusted LAN v2 zero-prompt auto-reconnect succeeded.");
        }

        storeA.Update(s => s.TrustedLanPeers.Clear());
        storeB.Update(s => s.TrustedLanPeers.Clear());
        await using (var transportA3 = new TrustedLanTransport(storeA, cng, wifi, optA))
        await using (var transportB3 = new TrustedLanTransport(storeB, cng, wifi, optB))
        {
            var promptCountA = 0;
            var confirmA3 = new TaskCompletionSource<PairConfirmationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmB3 = new TaskCompletionSource<PairConfirmationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            transportA3.PairConfirmationRequired += req => { Interlocked.Increment(ref promptCountA); confirmA3.TrySetResult(req); };
            transportB3.PairConfirmationRequired += req => confirmB3.TrySetResult(req);

            await transportA3.StartAsync(CancellationToken.None);
            await transportB3.StartAsync(CancellationToken.None);
            var reqA3 = await confirmA3.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var reqB3 = await confirmB3.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await transportA3.RespondToPairConfirmationAsync(reqA3.RequestId, false);
            await transportB3.RespondToPairConfirmationAsync(reqB3.RequestId, true);
            await Task.Delay(2500);
            Assert(transportA3.ConnectedPeer is null && transportB3.ConnectedPeer is null, "Rejected peer must not connect.");
            Assert(promptCountA == 1, $"Rejected peer must be ignored for 30s without re-prompting (count={promptCountA}).");
            Console.WriteLine("  [PASS] Trusted LAN v2 rejection & 30s suppression succeeded.");
        }
    }

    private static async Task TestOversizedFrameAttackAsync(ushort port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = client.GetStream();
        var header = new byte[5];
        header[0] = (byte)LanFrameType.AuthHello;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), 13 * 1024 * 1024 + 1);
        await stream.WriteAsync(header);
        await stream.FlushAsync();
        var buf = new byte[1];
        var read = await stream.ReadAsync(buf);
        Assert(read == 0, "Server must close connection immediately on > 13 MiB frame.");
    }

    private static async Task TestForgedSignatureAttackAsync(ushort port)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pub = ecdsa.ExportSubjectPublicKeyInfo();
        var deviceId = CryptoCodec.DeviceId(pub);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = client.GetStream();

        var hello = new AuthHello(2, "windows", deviceId, "Attacker", "0123456789abcdef", 12345, Base64Url.Encode(pub), Base64Url.Encode(RandomNumberGenerator.GetBytes(32)));
        await LanProtocol.WriteJsonAsync(stream, LanFrameType.AuthHello, hello, CancellationToken.None);
        var challengeFrame = await LanProtocol.ReadFrameAsync(stream, CancellationToken.None);
        var challenge = LanProtocol.Deserialize<AuthChallenge>(challengeFrame.Payload);
        if (!challenge.Accepted) return;

        var fakeSig = new byte[64];
        fakeSig[0] = 0xAA;
        await LanProtocol.WriteJsonAsync(stream, LanFrameType.AuthConfirm, new AuthConfirm(challenge.PairId!, Base64Url.Encode(fakeSig)), CancellationToken.None);
        var acceptedFrame = await LanProtocol.ReadFrameAsync(stream, CancellationToken.None);
        var accepted = LanProtocol.Deserialize<AuthAccepted>(acceptedFrame.Payload);
        Assert(!accepted.Accepted, "Forged signature must be rejected by AuthAccepted(false).");
    }

    private static async Task RunServerE2ETestsAsync(string workRoot)
    {
        var serverRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "server"));
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        if (!File.Exists(Path.Combine(serverRoot, "host", "bin", configuration, "net10.0", "server-transfer-server.dll")) ||
            !File.Exists(Path.Combine(serverRoot, "admin", "bin", configuration, "net10.0", "server-transfer-admin.dll")))
            configuration = "Release";
        var serverDll = Path.Combine(serverRoot, "host", "bin", configuration, "net10.0", "server-transfer-server.dll");
        var adminDll = Path.Combine(serverRoot, "admin", "bin", configuration, "net10.0", "server-transfer-admin.dll");
        if (!File.Exists(serverDll) || !File.Exists(adminDll))
            throw new FileNotFoundException("Built server DLLs not found. Run dotnet build on server/ first.");

        var srvWork = Path.Combine(workRoot, "srv");
        var dataDir = Path.Combine(srvWork, "data");
        var stateDb = Path.Combine(srvWork, "state.db");
        Directory.CreateDirectory(dataDir);

        using var tlsKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=localhost", tlsKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        using var tlsCert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(7));
        var certPem = Path.Combine(srvWork, "server.crt");
        var keyPem = Path.Combine(srvWork, "server.key");
        File.WriteAllText(certPem, tlsCert.ExportCertificatePem());
        File.WriteAllText(keyPem, tlsKey.ExportPkcs8PrivateKeyPem());
        var spkiPin = Convert.ToBase64String(SHA256.HashData(tlsKey.ExportSubjectPublicKeyInfo()));

        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rootSpki = rootKey.ExportSubjectPublicKeyInfo();

        await RunAdminAsync(adminDll, stateDb, dataDir, "authority", "init", $"base64:{Base64Url.Encode(rootSpki)}");
        await RunAdminAsync(adminDll, stateDb, dataDir, "enrollment", "open");

        var port = GetFreeTcpPort();
        var serverUrl = $"https://127.0.0.1:{port}";
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(serverDll);
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        startInfo.Environment["ASPNETCORE_URLS"] = serverUrl;
        startInfo.Environment["FileTransfer__StateDatabase"] = stateDb;
        startInfo.Environment["FileTransfer__DataDirectory"] = dataDir;
        startInfo.Environment["Kestrel__Certificates__Default__Path"] = certPem;
        startInfo.Environment["Kestrel__Certificates__Default__KeyPath"] = keyPem;

        using var serverProcess = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start server process.");
        try
        {
            var cng = new CngIdentityKeyProvider();
            var storeA = new UnifiedSettingsStore(Path.Combine(srvWork, "clientA", "settings.json"));
            var storeB = new UnifiedSettingsStore(Path.Combine(srvWork, "clientB", "settings.json"));
            var inboxA = Path.Combine(srvWork, "clientA", "inbox");
            var inboxB = Path.Combine(srvWork, "clientB", "inbox");
            Directory.CreateDirectory(inboxA);
            Directory.CreateDirectory(inboxB);
            storeA.Update(s => { s.DeviceName = "SrvPeer-A"; s.InboxPath = inboxA; });
            storeB.Update(s => { s.DeviceName = "SrvPeer-B"; s.InboxPath = inboxB; });

            var wifi = new DummyWifiProvider();
            await WaitForServerLiveAsync(serverUrl, spkiPin, storeA, cng, wifi);

            await EnrollDeviceAsync(adminDll, stateDb, dataDir, rootKey, storeA, cng, serverUrl, spkiPin, "SrvPeer-A");
            await EnrollDeviceAsync(adminDll, stateDb, dataDir, rootKey, storeB, cng, serverUrl, spkiPin, "SrvPeer-B");
            CreatedCngKeys.Add(storeA.Load().IdentityKeyName!);
            CreatedCngKeys.Add(storeB.Load().IdentityKeyName!);

            await using var clientA = new ServerTransport(storeA, cng);
            await using var clientB = new ServerTransport(storeB, cng);

            var connectedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connectedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            clientA.PeerChanged += p => { if (p is not null) connectedA.TrySetResult(); };
            clientB.PeerChanged += p => { if (p is not null) connectedB.TrySetResult(); };

            await clientA.StartAsync(CancellationToken.None);
            await clientB.StartAsync(CancellationToken.None);
            await Task.WhenAll(connectedA.Task, connectedB.Task).WaitAsync(TimeSpan.FromSeconds(10));

            var textTcs = new TaskCompletionSource<ReceivedTextEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<ReceivedTextEvent> srvTextHandler = ev => textTcs.TrySetResult(ev);
            clientB.TextReceived += srvTextHandler;
            await clientA.SendTextAsync("加密文字 E2EE 测试 ✓", CancellationToken.None);
            var rxText = await textTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert(rxText.Text == "加密文字 E2EE 测试 ✓", "Server text mismatch.");
            clientB.TextReceived -= srvTextHandler;

            var srcDir = Path.Combine(srvWork, "src");
            var folder = Path.Combine(srcDir, "docs", "nested");
            Directory.CreateDirectory(folder);
            var bigFile = Path.Combine(srcDir, "payload.bin");
            var bigBytes = CreateDeterministicFile(bigFile, 9 * 1024 * 1024 + 4242);
            File.WriteAllText(Path.Combine(folder, "readme.txt"), "server-nested-ok");
            File.WriteAllText(Path.Combine(inboxB, "payload.bin"), "keep-original");

            var rxDone = new TaskCompletionSource<TransferCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<TransferCompletedEvent> firstDoneHandler = ev => rxDone.TrySetResult(ev);
            clientB.TransferCompleted += firstDoneHandler;
            await clientA.SendFilesAsync([bigFile, Path.Combine(srcDir, "docs")], CancellationToken.None);
            var done = await rxDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
            clientB.TransferCompleted -= firstDoneHandler;
            Assert(done.Succeeded, $"Server transfer receive failed: {done.Message}");
            var actualRenamed = done.FinalizedItems.First(i => i.OriginalTopLevel == "payload.bin").ActualPath;
            Assert(Path.GetFileName(actualRenamed) == "payload (1).bin", $"Expected payload (1).bin, got {actualRenamed}");
            Assert(File.ReadAllText(Path.Combine(inboxB, "payload.bin")) == "keep-original", "Server receive overwrote existing file.");
            Assert(SHA256.HashData(File.ReadAllBytes(actualRenamed)).AsSpan().SequenceEqual(SHA256.HashData(bigBytes)), "Server big file hash mismatch.");
            Assert(File.ReadAllText(StagingSink.ResolveActualPath("docs/nested/readme.txt", done.FinalizedItems)) == "server-nested-ok", "Server nested file mismatch.");

            var longSrvText = BuildMultilineLongText(200 * 1024);
            var longTextTcs = new TaskCompletionSource<ReceivedTextEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<ReceivedTextEvent> longTextHandler = ev => longTextTcs.TrySetResult(ev);
            clientB.TextReceived += longTextHandler;
            await clientA.SendTextAsync(longSrvText, CancellationToken.None);
            var rxLongText = await longTextTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            clientB.TextReceived -= longTextHandler;
            Assert(string.Equals(rxLongText.Text, longSrvText, StringComparison.Ordinal), "Server 200 KiB multiline text mismatch.");

            var rapidFile = Path.Combine(srcDir, "rapid.bin");
            var rapidBytes = CreateDeterministicFile(rapidFile, 128 * 1024);
            var rapidFileCount = 0;
            var rapidTexts = new List<string>();
            var rapidSync = new object();
            var rapidAllReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<ReceivedTextEvent> rapidTextHandler = ev =>
            {
                lock (rapidSync)
                {
                    rapidTexts.Add(ev.Text);
                    if (rapidTexts.Count == 3 && rapidFileCount == 2) rapidAllReceived.TrySetResult();
                }
            };
            Action<TransferCompletedEvent> rapidFileHandler = ev =>
            {
                if (!ev.Succeeded) rapidAllReceived.TrySetException(new InvalidOperationException($"Rapid receive failed: {ev.Message}"));
                lock (rapidSync)
                {
                    rapidFileCount++;
                    if (rapidTexts.Count == 3 && rapidFileCount == 2) rapidAllReceived.TrySetResult();
                }
            };
            clientB.TextReceived += rapidTextHandler;
            clientB.TransferCompleted += rapidFileHandler;
            await clientA.SendTextAsync("rapid-1\r\nline2", CancellationToken.None);
            await clientA.SendFilesAsync([rapidFile], CancellationToken.None);
            await clientA.SendTextAsync("rapid-2\n\nline3", CancellationToken.None);
            await clientA.SendFilesAsync([rapidFile], CancellationToken.None);
            await clientA.SendTextAsync("rapid-3", CancellationToken.None);
            await rapidAllReceived.Task.WaitAsync(TimeSpan.FromSeconds(30));
            clientB.TextReceived -= rapidTextHandler;
            clientB.TransferCompleted -= rapidFileHandler;
            Assert(rapidTexts.Count == 3 && rapidFileCount == 2, "Rapid consecutive server transfers dropped an item.");
            Assert(rapidTexts[0] == "rapid-1\r\nline2" && rapidTexts[1] == "rapid-2\n\nline3" && rapidTexts[2] == "rapid-3", "Rapid text sequence or newlines corrupted.");
            Assert(SHA256.HashData(File.ReadAllBytes(Path.Combine(inboxB, "rapid.bin"))).AsSpan().SequenceEqual(SHA256.HashData(rapidBytes)), "Rapid file hash mismatch.");
            Assert(File.Exists(Path.Combine(inboxB, "rapid (1).bin")), "Second rapid file should auto-rename to rapid (1).bin.");

            var cancelFile = Path.Combine(srcDir, "cancel.bin");
            CreateDeterministicFile(cancelFile, 16 * 1024 * 1024);
            var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnProgress(TransferProgress p) { if (p.CompletedChunks >= 1) cancelStarted.TrySetResult(); }
            clientA.ProgressChanged += OnProgress;
            using var cancelCts = new CancellationTokenSource();
            var sendTask = clientA.SendFilesAsync([cancelFile], cancelCts.Token);
            await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            cancelCts.Cancel();
            await clientA.CancelCurrentTransferAsync();
            var sendFailedAsExpected = false;
            try { await sendTask; }
            catch (Exception) { sendFailedAsExpected = true; }
            clientA.ProgressChanged -= OnProgress;
            Assert(sendFailedAsExpected, "Cancelled server transfer must NOT report success.");
            await Task.Delay(500);
            Assert(!Directory.EnumerateDirectories(inboxB, "*.part").Any(), "Cancelled receive must leave ZERO .part directories.");
            Assert(!File.Exists(Path.Combine(inboxB, "cancel.bin")), "Cancelled receive must not pollute inbox.");

            var apiEx = new ApiException("PAYLOAD_NOT_FOUND", 404);
            Assert(apiEx.Code == "PAYLOAD_NOT_FOUND" && apiEx.StatusCode == 404, "404 PAYLOAD_NOT_FOUND mapping mismatch.");
            var notFoundEx = new ApiException("TRANSFER_NOT_FOUND", 404);
            Assert(notFoundEx.Code == "TRANSFER_NOT_FOUND", "404 TRANSFER_NOT_FOUND mapping mismatch.");

            Console.WriteLine("  [PASS] ServerTransport E2E: enrollment, E2EE text, 9 MiB file/folder, auto-rename path, transfer.completed, cancel cleanup & 404 codes.");
        }
        finally
        {
            if (!serverProcess.HasExited) serverProcess.Kill(true);
            serverProcess.WaitForExit(3000);
        }
    }

    private static async Task WaitForServerLiveAsync(string url, string pin, UnifiedSettingsStore tempStore, IIdentityKeyProvider cng, IWifiNetworkProvider wifi)
    {
        tempStore.Update(s => { s.Server.ServerUrl = url; s.Server.ServerSpkiSha256 = pin; });
        var key = cng.EnsureKey(null);
        CreatedCngKeys.Add(key);
        var api = new ServerApiClient(url, pin);
        await using (api)
        {
            for (var attempt = 0; attempt < 40; attempt++)
            {
                try
                {
                    await api.GetEnrollmentAsync("00000000000000000000000000000000", "invalid", CancellationToken.None);
                    return;
                }
                catch (ApiException) { return; }
                catch { await Task.Delay(250); }
            }
        }
        throw new TimeoutException("Test server failed to start.");
    }

    private static async Task EnrollDeviceAsync(
        string adminDll,
        string stateDb,
        string dataDir,
        ECDsa rootKey,
        UnifiedSettingsStore store,
        IIdentityKeyProvider cng,
        string serverUrl,
        string spkiPin,
        string deviceName)
    {
        var enrollmentClient = new ServerEnrollmentClient(store, cng);
        var display = await enrollmentClient.BeginAsync(serverUrl, spkiPin, deviceName, CancellationToken.None);
        var pubKey = cng.ExportPublicKey(store.Load().IdentityKeyName!);
        var certBytes = BuildCertificate(1, RandomNumberGenerator.GetInt32(1, int.MaxValue), display.DeviceId, DateTimeOffset.UtcNow, pubKey);
        var rootSig = rootKey.SignData(certBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        await RunAdminAsync(adminDll, stateDb, dataDir, "enrollment", "approve", display.EnrollmentId, $"base64:{Base64Url.Encode(certBytes)}", $"base64:{Base64Url.Encode(rootSig)}");
        await enrollmentClient.WaitForApprovalAsync(display, null, CancellationToken.None);
    }

    private static byte[] BuildCertificate(ushort version, int serial, string deviceId, DateTimeOffset issuedAt, byte[] publicKey)
    {
        var domain = Encoding.UTF8.GetBytes("file-transfer/certificate/v1\0");
        var idBytes = Convert.FromHexString(deviceId);
        var buffer = new byte[domain.Length + 2 + 8 + 16 + 8 + 4 + publicKey.Length];
        var offset = 0;
        domain.CopyTo(buffer, offset); offset += domain.Length;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(offset), version); offset += 2;
        BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(offset), (ulong)serial); offset += 8;
        idBytes.CopyTo(buffer, offset); offset += 16;
        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(offset), issuedAt.ToUnixTimeSeconds()); offset += 8;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset), (uint)publicKey.Length); offset += 4;
        publicKey.CopyTo(buffer, offset);
        return buffer;
    }

    private static async Task RunAdminAsync(string adminDll, string stateDb, string dataDir, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(adminDll);
        startInfo.ArgumentList.Add("--state");
        startInfo.ArgumentList.Add(stateDb);
        startInfo.ArgumentList.Add("--data");
        startInfo.ArgumentList.Add(dataDir);
        foreach (var arg in arguments) startInfo.ArgumentList.Add(arg);
        using var proc = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start admin tool.");
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Admin command failed ({proc.ExitCode}): {stderr} {stdout}");
    }

    private static string BuildMultilineLongText(int targetBytes)
    {
        var sb = new StringBuilder(targetBytes + 128);
        var lineIndex = 0;
        while (Encoding.UTF8.GetByteCount(sb.ToString()) < targetBytes)
        {
            sb.Append($"第 {lineIndex} 行：测试多行换行与 Emoji 🚀✓\r\n");
            if (lineIndex % 5 == 0) sb.Append("\r\n");
            if (lineIndex % 7 == 0) sb.Append("LF-only line\n");
            lineIndex++;
        }
        return sb.ToString();
    }

    private static byte[] CreateDeterministicFile(string path, int length)
    {
        var bytes = new byte[length];
        new Random(42).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return bytes;
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(linkPath);
        startInfo.ArgumentList.Add(targetPath);
        using var proc = Process.Start(startInfo)!;
        proc.WaitForExit();
        Assert(proc.ExitCode == 0, "Failed to create test junction.");
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"ASSERTION FAILED: {message}");
    }

    private static void AssertThrows<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"ASSERTION FAILED (expected {typeof(T).Name}): {message}");
    }

    private sealed class DummyWifiProvider : IWifiNetworkProvider
    {
        public event Action? Changed;
        public void Notify() => Changed?.Invoke();
        public WifiSnapshot? Current { get; set; }
        public int Reads { get; private set; }
        public WifiSnapshot? GetCurrent() { Reads++; return Current; }
        public bool HasWifiAdapter() => true;
        public void Dispose() { }
    }
}
