using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace ServerTransfer.Windows;

public sealed class ServerApi : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly byte[] _pin;
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _eventsCancellation;
    private Task? _eventsTask;
    private string? _token;

    public ServerApi(ClientSettings settings)
    {
        ClientSettingsStore.Validate(settings);
        _baseUri = new Uri(settings.ServerUrl + "/");
        _pin = Convert.FromBase64String(settings.ServerSpkiSha256);
        var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, certificate, _, _) => ValidateCertificate(certificate) };
        _http = new HttpClient(handler) { BaseAddress = _baseUri, Timeout = TimeSpan.FromSeconds(45) };
    }

    public event Action<ServerEventMessage>? EventReceived;
    public event Action? ConnectionLost;
    public bool IsConnected => _token is not null;

    public Task<EnrollmentCreatedResponse> CreateEnrollmentAsync(EnrollmentCreateRequest request, CancellationToken cancellationToken) => PostAsync<EnrollmentCreateRequest, EnrollmentCreatedResponse>("api/v1/enrollments", request, null, cancellationToken);

    public async Task<EnrollmentStatusResponse> GetEnrollmentAsync(string id, string credential, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/v1/enrollments/{Token(id)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Enrollment", credential);
        return await SendJsonAsync<EnrollmentStatusResponse>(request, cancellationToken);
    }

    public async Task<SessionResponse> ConnectAsync(ClientSettings settings, IdentityKey identity, CancellationToken cancellationToken)
    {
        if (!settings.IsAuthorized) throw new ClientException("设备尚未授权。");
        var challenge = await PostAsync<ChallengeRequest, ChallengeResponse>("api/v1/sessions/challenge", new(settings.DeviceId!), null, cancellationToken);
        var message = CryptoCodec.SessionMessage(settings.DeviceId!, Convert.FromHexString(challenge.SessionId), Base64Url.Decode(challenge.Challenge), challenge.ServerTime);
        var signature = identity.Sign(settings.IdentityKeyName!, message);
        var session = await PostAsync<SessionCreateRequest, SessionResponse>("api/v1/sessions", new(settings.DeviceId!, challenge.SessionId, settings.Certificate!, settings.RootSignature!, Base64Url.Encode(signature)), null, cancellationToken);
        _token = session.AccessToken;
        await StartEventsAsync(cancellationToken);
        return session;
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        await StopEventsAsync();
        if (_token is null) return;
        try { using var request = Authorized(HttpMethod.Delete, "api/v1/sessions/current"); using var response = await _http.SendAsync(request, cancellationToken); }
        catch (HttpRequestException) { }
        _token = null;
    }

    public async Task<PeerResponse?> GetPeerAsync(CancellationToken cancellationToken)
    {
        using var request = Authorized(HttpMethod.Get, "api/v1/sessions/peer");
        using var response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        return await ReadJsonAsync<PeerResponse>(response, cancellationToken);
    }

    public Task SetRoleAsync(string role, CancellationToken cancellationToken) => PutNoResultAsync("api/v1/sessions/role", new RoleRequest(role), cancellationToken);
    public Task<TransferResponse> CreateTransferAsync(TransferCreateRequest request, CancellationToken cancellationToken) => PostAsync<TransferCreateRequest, TransferResponse>("api/v1/transfers", request, _token, cancellationToken);
    public Task<TransferResponse> GetTransferAsync(string id, CancellationToken cancellationToken) => GetJsonAsync<TransferResponse>($"api/v1/transfers/{Token(id)}", cancellationToken);
    public Task PutPeerHandshakeAsync(string id, byte[] handshake, CancellationToken cancellationToken) => PutNoResultAsync($"api/v1/transfers/{Token(id)}/handshake", new HandshakeRequest(Base64Url.Encode(handshake)), cancellationToken);
    public Task PutManifestAsync(string id, byte[] data, CancellationToken cancellationToken) => PutBytesAsync($"api/v1/transfers/{Token(id)}/manifest", data, cancellationToken);
    public Task<byte[]> GetManifestAsync(string id, CancellationToken cancellationToken) => GetBytesAsync($"api/v1/transfers/{Token(id)}/manifest", cancellationToken);
    public Task PutChunkAsync(string id, int index, byte[] data, CancellationToken cancellationToken) => PutBytesAsync($"api/v1/transfers/{Token(id)}/chunks/{index}", data, cancellationToken);
    public Task<byte[]> GetChunkAsync(string id, int index, CancellationToken cancellationToken) => GetBytesAsync($"api/v1/transfers/{Token(id)}/chunks/{index}", cancellationToken);
    public Task PutCommitAsync(string id, byte[] data, CancellationToken cancellationToken) => PostNoResultAsync($"api/v1/transfers/{Token(id)}/commit", new CommitRequest(Base64Url.Encode(data)), cancellationToken);
    public async Task<byte[]> GetCommitAsync(string id, CancellationToken cancellationToken) => Base64Url.Decode((await GetJsonAsync<CommitRequest>($"api/v1/transfers/{Token(id)}/commit", cancellationToken)).Data);
    public Task AcknowledgeAsync(string id, CancellationToken cancellationToken) => PostNoResultAsync($"api/v1/transfers/{Token(id)}/ack", new AckRequest(true), cancellationToken);

    public async Task DeleteTransferAsync(string id, CancellationToken cancellationToken)
    {
        using var request = Authorized(HttpMethod.Delete, $"api/v1/transfers/{Token(id)}");
        using var response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task StartEventsAsync(CancellationToken cancellationToken)
    {
        var eventsCancellation = new CancellationTokenSource();
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {_token}");
        socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && ValidateCertificate(new X509Certificate2(certificate));
        var builder = new UriBuilder(new Uri(_baseUri, "api/v1/events")) { Scheme = "wss" };
        try
        {
            await socket.ConnectAsync(builder.Uri, cancellationToken);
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        catch { }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _token = null;
                ConnectionLost?.Invoke();
            }
        }
    }

    private static async Task SendHeartbeatsAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var message = Encoding.UTF8.GetBytes("{\"type\":\"heartbeat\"}");
        while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            await socket.SendAsync(message, WebSocketMessageType.Text, true, cancellationToken);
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
                if (stream.Length > 65536) throw new ClientException("服务器事件过大。");
            } while (!result.EndOfMessage);
            var message = JsonSerializer.Deserialize<ServerEventMessage>(stream.ToArray(), JsonOptions);
            if (message is not null) EventReceived?.Invoke(message);
        }
    }

    private async Task StopEventsAsync()
    {
        if (_eventsCancellation is null) return;
        _eventsCancellation.Cancel();
        try { if (_eventsTask is not null) await _eventsTask; } catch { }
        _socket?.Dispose();
        _eventsCancellation.Dispose(); _eventsCancellation = null; _eventsTask = null; _socket = null;
    }

    private bool ValidateCertificate(X509Certificate2? certificate)
    {
        if (certificate is null) return false;
        try { using var key = certificate.GetECDsaPublicKey(); return key is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(key.ExportSubjectPublicKeyInfo()), _pin); }
        catch (CryptographicException) { return false; }
    }

    private HttpRequestMessage Authorized(HttpMethod method, string path)
    {
        if (_token is null) throw new ClientException("尚未连接服务器。");
        var request = new HttpRequestMessage(method, path); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token); return request;
    }

    private async Task<T> GetJsonAsync<T>(string path, CancellationToken cancellationToken) { using var request = Authorized(HttpMethod.Get, path); return await SendJsonAsync<T>(request, cancellationToken); }
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest value, string? token, CancellationToken cancellationToken) { using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Json(value) }; if (token is not null) request.Headers.Authorization = new("Bearer", token); return await SendJsonAsync<TResponse>(request, cancellationToken); }
    private async Task PutNoResultAsync<T>(string path, T value, CancellationToken cancellationToken) { using var request = Authorized(HttpMethod.Put, path); request.Content = Json(value); using var response = await _http.SendAsync(request, cancellationToken); await EnsureSuccessAsync(response, cancellationToken); }
    private async Task PostNoResultAsync<T>(string path, T value, CancellationToken cancellationToken) { using var request = Authorized(HttpMethod.Post, path); request.Content = Json(value); using var response = await _http.SendAsync(request, cancellationToken); await EnsureSuccessAsync(response, cancellationToken); }
    private async Task PutBytesAsync(string path, byte[] value, CancellationToken cancellationToken) { using var request = Authorized(HttpMethod.Put, path); request.Content = new ByteArrayContent(value); request.Content.Headers.ContentType = new("application/octet-stream"); using var response = await _http.SendAsync(request, cancellationToken); await EnsureSuccessAsync(response, cancellationToken); }
    private async Task<byte[]> GetBytesAsync(string path, CancellationToken cancellationToken) { using var request = Authorized(HttpMethod.Get, path); using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken); await EnsureSuccessAsync(response, cancellationToken); return await response.Content.ReadAsByteArrayAsync(cancellationToken); }
    private async Task<T> SendJsonAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken) { using var response = await _http.SendAsync(request, cancellationToken); return await ReadJsonAsync<T>(response, cancellationToken); }
    private static StringContent Json<T>(T value) => new(JsonSerializer.Serialize(value, JsonOptions), Encoding.UTF8, "application/json");

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken);
        try { return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken) ?? throw new JsonException(); }
        catch (JsonException exception) { throw new ClientException("服务器返回的数据无效。", exception); }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        string code = "TRANSFER_FAILED";
        try { code = (await response.Content.ReadFromJsonAsync<ErrorResponse>(JsonOptions, cancellationToken))?.Code ?? code; } catch { }
        throw new ApiException(code, (int)response.StatusCode);
    }

    private static string Token(string value) => value.Length > 0 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ? value : throw new ClientException("标识符无效。");

    public async ValueTask DisposeAsync() { await DisconnectAsync(CancellationToken.None); _http.Dispose(); }
}
