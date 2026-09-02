using System.Net.WebSockets;
using System.Threading.RateLimiting;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using ServerTransfer.Server;

var builder = WebApplication.CreateBuilder(args);
var configured = builder.Configuration.GetSection("FileTransfer").Get<ServerOptions>() ?? new ServerOptions();
builder.Services.AddServerTransfer(configured);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
        await context.HttpContext.Response.WriteAsJsonAsync(new ErrorResponse("RATE_LIMITED"), cancellationToken);
    options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetConcurrencyLimiter(
            "global",
            _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = 32,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            })),
        PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetTokenBucketLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 120,
                TokensPerPeriod = 60,
                ReplenishmentPeriod = TimeSpan.FromSeconds(2),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            })));
    options.AddPolicy("session-create", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("enrollment-create", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
});
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = ServerOptions.MaxManifestBytes + 1024L;
    options.Limits.MaxConcurrentConnections = 64;
    options.Limits.MaxConcurrentUpgradedConnections = 4;
    options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
    options.Limits.Http2.MaxStreamsPerConnection = 16;
});

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(5) });
app.Use(async (context, next) =>
{
    try
    {
        if (!context.Request.IsHttps)
        {
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            await context.Response.WriteAsJsonAsync(new ErrorResponse("HTTPS_REQUIRED"));
            return;
        }
        await next(context);
    }
    catch (ProtocolException exception)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = exception.StatusCode;
            await context.Response.WriteAsJsonAsync(new ErrorResponse(exception.Code));
        }
    }
    catch (BadHttpRequestException)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new ErrorResponse("INVALID_REQUEST"));
        }
    }
    catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new ErrorResponse("STATE_STORE_BUSY"));
        }
    }
});
app.UseRateLimiter();

await app.Services.GetRequiredService<StateStore>().InitializeAsync();

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));

app.MapPost("/api/v1/enrollments", async (EnrollmentCreateRequest request, EnrollmentService service, CancellationToken ct) =>
    Results.Json(await service.CreateAsync(request, ct), statusCode: StatusCodes.Status201Created))
    .RequireRateLimiting("enrollment-create");

app.MapGet("/api/v1/enrollments/{id}", async (string id, HttpContext context, EnrollmentService service, CancellationToken ct) =>
{
    var token = EnrollmentToken(context.Request.Headers.Authorization.ToString());
    return Results.Ok(await service.GetAsync(id, token, ct));
});

app.MapPost("/api/v1/sessions/challenge", async (ChallengeRequest request, AuthenticationService service, CancellationToken ct) =>
    Results.Ok(await service.CreateChallengeAsync(request, ct)))
    .RequireRateLimiting("session-create");

app.MapPost("/api/v1/sessions", async (SessionCreateRequest request, AuthenticationService service, CancellationToken ct) =>
    Results.Ok(await service.CreateSessionAsync(request, ct)))
    .RequireRateLimiting("session-create");

app.MapDelete("/api/v1/sessions/current", async (HttpContext context, SeatManager seats, CancellationToken ct) =>
{
    var token = BearerToken(context);
    await seats.AuthenticateAsync(token, true, ct);
    await seats.ReleaseTokenAsync(token, ct);
    return Results.NoContent();
});

app.MapGet("/api/v1/sessions/peer", async (HttpContext context, SeatManager seats, StateStore store, CancellationToken ct) =>
{
    var session = await CurrentSessionAsync(context, seats, ct);
    var peer = await seats.GetPeerAsync(session.DeviceId, ct);
    if (peer is null) return Results.NoContent();
    var device = await store.GetDeviceAsync(peer.DeviceId, ct) ?? throw ProtocolException.Unauthorized();
    return Results.Ok(new PeerResponse(peer.DeviceId, peer.DeviceName, peer.Role.ToString().ToLowerInvariant(), Base64Url.Encode(device.Certificate), Base64Url.Encode(device.RootSignature)));
});

app.MapPut("/api/v1/sessions/role", async (RoleRequest request, HttpContext context, SeatManager seats, CancellationToken ct) =>
{
    var role = request.Role.ToLowerInvariant() switch { "send" => DeviceRole.Send, "receive" => DeviceRole.Receive, "none" => DeviceRole.None, _ => throw ProtocolException.BadRequest("INVALID_ROLE") };
    var session = await seats.SetRoleAsync(BearerToken(context), role, ct);
    return Results.Ok(new { role = session.Role.ToString().ToLowerInvariant() });
});

app.MapPost("/api/v1/transfers", async (TransferCreateRequest request, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
    Results.Json(await transfers.CreateAsync(await CurrentSessionAsync(context, seats, ct), request, ct), statusCode: StatusCodes.Status201Created));

app.MapGet("/api/v1/transfers/{id}", async (string id, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
    Results.Ok(await transfers.GetForParticipantAsync(await CurrentSessionAsync(context, seats, ct), id, ct)));

app.MapPut("/api/v1/transfers/{id}/handshake", async (string id, HandshakeRequest request, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
{
    await transfers.PutPeerHandshakeAsync(await CurrentSessionAsync(context, seats, ct), id, Base64Url.Decode(request.Handshake), ct);
    return Results.NoContent();
});

app.MapPut("/api/v1/transfers/{id}/manifest", async (string id, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
{
    await transfers.PutManifestAsync(await CurrentSessionAsync(context, seats, ct), id, context.Request.Body, ct);
    return Results.NoContent();
}).DisableAntiforgery();

app.MapGet("/api/v1/transfers/{id}/manifest", async (string id, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
    Results.Stream(await transfers.OpenManifestAsync(await CurrentSessionAsync(context, seats, ct), id, ct), "application/octet-stream"));

app.MapPut("/api/v1/transfers/{id}/chunks/{index:int}", async (string id, int index, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
{
    await transfers.PutChunkAsync(await CurrentSessionAsync(context, seats, ct), id, index, context.Request.Body, ct);
    return Results.NoContent();
}).DisableAntiforgery();

app.MapGet("/api/v1/transfers/{id}/chunks/{index:int}", async (string id, int index, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
    Results.Stream(await transfers.OpenChunkAsync(await CurrentSessionAsync(context, seats, ct), id, index, ct), "application/octet-stream"));

app.MapPost("/api/v1/transfers/{id}/commit", async (string id, CommitRequest request, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
{
    await transfers.PutCommitAsync(await CurrentSessionAsync(context, seats, ct), id, Base64Url.Decode(request.Data), ct);
    return Results.NoContent();
});

app.MapGet("/api/v1/transfers/{id}/commit", async (string id, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
    Results.Ok(new CommitRequest(Base64Url.Encode(await transfers.GetCommitAsync(await CurrentSessionAsync(context, seats, ct), id, ct)))));

app.MapPost("/api/v1/transfers/{id}/ack", async (string id, AckRequest request, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
{
    await transfers.AckAsync(await CurrentSessionAsync(context, seats, ct), id, request.Verified, ct);
    return Results.NoContent();
});

app.MapDelete("/api/v1/transfers/{id}", async (string id, HttpContext context, SeatManager seats, TransferService transfers, CancellationToken ct) =>
{
    await transfers.DeleteAsync(await CurrentSessionAsync(context, seats, ct), id, "transfer.deleted", ct);
    return Results.NoContent();
});

app.MapGet("/api/v1/events", HandleEventsAsync);

await app.RunAsync();

static Task<SessionContext> CurrentSessionAsync(HttpContext context, SeatManager seats, CancellationToken cancellationToken) =>
    seats.AuthenticateAsync(BearerToken(context), true, cancellationToken);

static string BearerToken(HttpContext context)
{
    var header = context.Request.Headers.Authorization.ToString();
    if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && header.Length > 7) return header[7..].Trim();
    throw ProtocolException.Unauthorized();
}

static string EnrollmentToken(string header)
{
    if (header.StartsWith("Enrollment ", StringComparison.OrdinalIgnoreCase) && header.Length > 11) return header[11..].Trim();
    throw ProtocolException.Unauthorized();
}

static async Task HandleEventsAsync(HttpContext context, SeatManager seats, EventHub events)
{
    if (!context.WebSockets.IsWebSocketRequest) throw ProtocolException.BadRequest("WEBSOCKET_REQUIRED");
    var token = BearerToken(context);
    var session = await seats.AuthenticateAsync(token, true, context.RequestAborted);
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var subscription = events.Subscribe(session.DeviceId);
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    try
    {
        var send = SendEventsAsync(socket, subscription.Reader, linked.Token);
        var receive = ReceiveEventsAsync(socket, token, seats, linked.Token);
        await Task.WhenAny(send, receive);
        linked.Cancel();
        try { await Task.WhenAll(send, receive); } catch (OperationCanceledException) { }
    }
    finally
    {
        events.Unsubscribe(session.DeviceId, subscription.Id);
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None);
    }
}

static async Task SendEventsAsync(WebSocket socket, System.Threading.Channels.ChannelReader<ServerEvent> reader, CancellationToken cancellationToken)
{
    await foreach (var message in reader.ReadAllAsync(cancellationToken))
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await socket.SendAsync(data, WebSocketMessageType.Text, true, cancellationToken);
    }
}

static async Task ReceiveEventsAsync(WebSocket socket, string token, SeatManager seats, CancellationToken cancellationToken)
{
    var buffer = new byte[1024];
    while (socket.State == WebSocketState.Open)
    {
        var result = await socket.ReceiveAsync(buffer, cancellationToken);
        if (result.MessageType == WebSocketMessageType.Close) return;
        if (!result.EndOfMessage || result.MessageType != WebSocketMessageType.Text) throw ProtocolException.BadRequest("INVALID_EVENT_MESSAGE");
        using var json = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
        if (!json.RootElement.TryGetProperty("type", out var type) || type.GetString() != "heartbeat") throw ProtocolException.BadRequest("INVALID_EVENT_MESSAGE");
        await seats.HeartbeatAsync(token, cancellationToken);
    }
}

public partial class Program;
