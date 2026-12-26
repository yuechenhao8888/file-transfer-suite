using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Storage;

namespace FT.Windows.Core.Transports.Server;

public sealed class ServerApiClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly byte[] _spkiPin;
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _eventsCancellation;
    private Task? _eventsTask;
    private string? _accessToken;

    public ServerApiClient(string serverUrl, string serverSpkiSha256)
    {
        var (normalizedUrl, pin) = UnifiedSettingsStore.ValidateServerEndpoint(serverUrl, serverSpkiSha256);
        _baseUri = new Uri(normalizedUrl + "/");
        _spkiPin = pin;
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) => ValidateCertificate(certificate)
        };
        _http = new HttpClient(handler) { BaseAddress = _baseUri, Timeout = TimeSpan.FromSeconds(45) };
    }

    public event Action<ServerEventMessage>? EventReceived;
    public event Action? ConnectionLost;
    public bool IsConnected => _accessToken is not null;

    public Task<EnrollmentCreatedResponse> CreateEnrollmentAsync(EnrollmentCreateRequest request, CancellationToken cancellationToken) =>
        PostAsync<EnrollmentCreateRequest, EnrollmentCreatedResponse>("api/v1/enrollments", request, null, cancellationToken);

    public async Task<EnrollmentStatusResponse> GetEnrollmentAsync(string id, string credential, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/v1/enrollments/{SafeSegment(id)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Enrollment", credential);
        return await SendJsonAsync<EnrollmentStatusResponse>(request, cancellationToken);
    }

    public async Task<SessionResponse> ConnectAsync(AppSettings settings, IIdentityKeyProvider identity, CancellationToken cancellationToken)
    {
        if (!settings.Server.IsAuthorized || string.IsNullOrWhiteSpace(settings.IdentityKeyName))
            throw new TransportException(NoticeCode.ServerUnauthorized);
        var challenge = await PostAsync<ChallengeRequest, ChallengeResponse>(
            "api/v1/sessions/challenge",
            new ChallengeRequest(settings.Server.DeviceId!),
            null,
            cancellationToken);
        var message = CryptoCodec.SessionMessage(
            settings.Server.DeviceId!,
            Convert.FromHexString(challenge.SessionId),
            Base64Url.Decode(challenge.Challenge),
            challenge.ServerTime);
        var signature = identity.Sign(settings.IdentityKeyName, message);
        var session = await PostAsync<SessionCreateRequest, SessionResponse>(
            "api/v1/sessions",
            new SessionCreateRequest(
                settings.Server.DeviceId!,
                challenge.SessionId,
                settings.Server.Certificate!,
                settings.Server.RootSignature!,
                Base64Url.Encode(signature)),
            null,
            cancellationToken);
        _accessToken = session.AccessToken;
        await StartEventsAsync(cancellationToken);
        return session;
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        await StopEventsAsync();
        var token = _accessToken;
        _accessToken = null;
        if (token is null) return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, "api/v1/sessions/current");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(request, cancellationToken);
        }
        catch { }
    }

    public async Task<PeerResponse?> GetPeerAsync(CancellationToken cancellationToken)
    {
        using var response = await SendWithRateLimitRetryAsync(() => Authorized(HttpMethod.Get, "api/v1/sessions/peer"), HttpCompletionOption.ResponseContentRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        return await ReadJsonAsync<PeerResponse>(response, cancellationToken);
    }

    public Task SetRoleAsync(string role, CancellationToken cancellationToken) =>
        PutJsonNoResultAsync("api/v1/sessions/role", new RoleRequest(role), cancellationToken);

    public Task<TransferResponse> CreateTransferAsync(TransferCreateRequest request, CancellationToken cancellationToken) =>
        PostAsync<TransferCreateRequest, TransferResponse>("api/v1/transfers", request, _accessToken, cancellationToken);

    public Task<TransferResponse> GetTransferAsync(string id, CancellationToken cancellationToken) =>
        GetJsonAsync<TransferResponse>($"api/v1/transfers/{SafeSegment(id)}", cancellationToken);

    public Task PutPeerHandshakeAsync(string id, byte[] handshake, CancellationToken cancellationToken) =>
        PutJsonNoResultAsync($"api/v1/transfers/{SafeSegment(id)}/handshake", new HandshakeRequest(Base64Url.Encode(handshake)), cancellationToken);

    public Task PutManifestAsync(string id, byte[] data, CancellationToken cancellationToken) =>
        PutBytesAsync($"api/v1/transfers/{SafeSegment(id)}/manifest", data, cancellationToken);

    public Task<byte[]> GetManifestAsync(string id, CancellationToken cancellationToken) =>
        GetBytesAsync($"api/v1/transfers/{SafeSegment(id)}/manifest", cancellationToken);

    public Task PutChunkAsync(string id, int index, byte[] data, CancellationToken cancellationToken) =>
        PutBytesAsync($"api/v1/transfers/{SafeSegment(id)}/chunks/{index}", data, cancellationToken);

    public Task<byte[]> GetChunkAsync(string id, int index, CancellationToken cancellationToken) =>
        GetBytesAsync($"api/v1/transfers/{SafeSegment(id)}/chunks/{index}", cancellationToken);

    public Task PutCommitAsync(string id, byte[] data, CancellationToken cancellationToken) =>
        PostJsonNoResultAsync($"api/v1/transfers/{SafeSegment(id)}/commit", new CommitRequest(Base64Url.Encode(data)), cancellationToken);

    public async Task<byte[]> GetCommitAsync(string id, CancellationToken cancellationToken) =>
        Base64Url.Decode((await GetJsonAsync<CommitRequest>($"api/v1/transfers/{SafeSegment(id)}/commit", cancellationToken)).Data);

    public Task AcknowledgeAsync(string id, CancellationToken cancellationToken) =>
        PostJsonNoResultAsync($"api/v1/transfers/{SafeSegment(id)}/ack", new AckRequest(true), cancellationToken);

    public async Task DeleteTransferAsync(string id, CancellationToken cancellationToken)
    {
        using var response = await SendWithRateLimitRetryAsync(() => Authorized(HttpMethod.Delete, $"api/v1/transfers/{SafeSegment(id)}"), HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task StartEventsAsync(CancellationToken cancellationToken)
    {
        var eventsCancellation = new CancellationTokenSource();
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {_accessToken}");
        socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is not null && ValidateCertificate(new X509Certificate2(certificate));
        var wsUri = new UriBuilder(new Uri(_baseUri, "api/v1/events")) { Scheme = "wss" }.Uri;
        try
        {
            await socket.ConnectAsync(wsUri, cancellationToken);
            _eventsCancellation = eventsCancellation;
            _socket = socket;
            _eventsTask = RunEventsAsync(socket, eventsCancellation.Token);
        }
        catch
        {
            eventsCancellation.Dispose();
            socket.Dispose();
            throw;
        }
    }

    private async Task RunEventsAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        try
        {
            using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var send = SendHeartbeatsAsync(socket, active.Token);
            var receive = ReceiveEventsAsync(socket, active.Token);
            await Task.WhenAny(send, receive);
            active.Cancel();
            try { await Task.WhenAll(send, receive); }
            catch (OperationCanceledException) when (active.IsCancellationRequested) { }
        }
        catch { }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _accessToken = null;
                ConnectionLost?.Invoke();
            }
        }
    }

    private static async Task SendHeartbeatsAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes("{\"type\":\"heartbeat\"}");
        while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            await socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken);
        }
    }

    private async Task ReceiveEventsAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[65536];
        while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            using var stream = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close) return;
                await stream.WriteAsync(buffer.AsMemory(0, result.Count), cancellationToken);
                if (stream.Length > 65536) throw new TransportException(NoticeCode.EventTooLarge);
            } while (!result.EndOfMessage);
            var message = JsonSerializer.Deserialize<ServerEventMessage>(stream.ToArray(), JsonOptions);
            if (message is not null) EventReceived?.Invoke(message);
        }
    }

    private async Task StopEventsAsync()
    {
        var cts = _eventsCancellation;
        var task = _eventsTask;
        var socket = _socket;
        _eventsCancellation = null;
        _eventsTask = null;
        _socket = null;
        if (cts is null) return;
        cts.Cancel();
        if (task is not null)
        {
            try { await task; } catch { }
        }
        socket?.Dispose();
        cts.Dispose();
    }

    private bool ValidateCertificate(X509Certificate2? certificate)
    {
        if (certificate is null) return false;
        try
        {
            using var key = certificate.GetECDsaPublicKey();
            return key is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(key.ExportSubjectPublicKeyInfo()), _spkiPin);
        }
        catch (CryptographicException) { return false; }
    }

    private HttpRequestMessage Authorized(HttpMethod method, string path)
    {
        var token = _accessToken ?? throw new TransportException(NoticeCode.NoServer);
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private async Task PutJsonNoResultAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        using var response = await SendWithRateLimitRetryAsync(() =>
        {
            var request = Authorized(HttpMethod.Put, path);
            request.Content = JsonContent(value);
            return request;
        }, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task PostJsonNoResultAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        using var response = await SendWithRateLimitRetryAsync(() =>
        {
            var request = Authorized(HttpMethod.Post, path);
            request.Content = JsonContent(value);
            return request;
        }, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task PutBytesAsync(string path, byte[] value, CancellationToken cancellationToken)
    {
        using var response = await SendWithRateLimitRetryAsync(() =>
        {
            var request = Authorized(HttpMethod.Put, path);
            request.Content = new ByteArrayContent(value);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return request;
        }, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task<byte[]> GetBytesAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendWithRateLimitRetryAsync(() => Authorized(HttpMethod.Get, path), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private async Task<T> SendJsonAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _http.SendAsync(request, cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    private async Task<T> GetJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await SendWithRateLimitRetryAsync(() => Authorized(HttpMethod.Get, path), HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest value, string? token, CancellationToken cancellationToken)
    {
        using var response = await SendWithRateLimitRetryAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent(value) };
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadJsonAsync<TResponse>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendWithRateLimitRetryAsync(
        Func<HttpRequestMessage> factory,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        int[] delaysMs = [300, 700, 1400, 2200];
        for (var attempt = 0; ; attempt++)
        {
            using var request = factory();
            var response = await _http.SendAsync(request, completionOption, cancellationToken);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= delaysMs.Length)
                return response;
            response.Dispose();
            await Task.Delay(delaysMs[attempt], cancellationToken);
        }
    }

    private static StringContent JsonContent<T>(T value) =>
        new(JsonSerializer.Serialize(value, JsonOptions), Encoding.UTF8, "application/json");

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken);
        try { return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken) ?? throw new JsonException(); }
        catch (JsonException exception) { throw new TransportException(NoticeCode.InvalidResponse, exception); }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var code = "TRANSFER_FAILED";
        try { code = (await response.Content.ReadFromJsonAsync<ErrorResponse>(JsonOptions, cancellationToken))?.Code ?? code; }
        catch { }
        throw new ApiException(code, (int)response.StatusCode);
    }

    private static string SafeSegment(string value) =>
        value.Length > 0 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            ? value
            : throw new TransportException(NoticeCode.BadId);

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync(CancellationToken.None);
        _http.Dispose();
    }
}
