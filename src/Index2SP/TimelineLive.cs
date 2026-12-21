using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Index2SP;

/// <summary>
/// /timeline (or its alias /timeline/live) opened as a WebSocket: a feed that pushes the same state /timeline/data returns, as
/// <c>{"type":"snapshot", ...}</c>, whenever a timer or the timeline changes, and at least once a
/// minute so service health stays fresh. Read-only; actions still go through POST /timeline/data.
/// </summary>
/// <remarks>
/// A browser attaches a saved Basic password to a WebSocket handshake from any site and no CORS
/// check applies, so the Authorization header only counts when there's no Origin header (watch
/// companions, scripts). Everyone else gets <c>{"type":"auth"}</c> and has to answer with
/// <c>{"password":"..."}</c> within 10 seconds.
/// </remarks>
internal static class TimelineLive
{
    public const string Path = TimelineSite.Path + "/live";
    private const int MaxClients = 16;
    private const int DefaultEntries = 10;
    private const int MaxEntries = 50;

    internal static TimeSpan AuthTimeout = TimeSpan.FromSeconds(10);
    internal static TimeSpan Refresh = TimeSpan.FromSeconds(60);
    /// <summary>Changes that land together (a webhook adds an entry and sets a timer) go out as one message.</summary>
    internal static TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static int _clients;

    /// <summary>Kept as an alias: /timeline itself answers WebSocket requests the same way.</summary>
    public static void Map(WebApplication app, AppConfig config, Logger log, WebhookServer server) =>
        app.Map(Path, (Delegate)((HttpContext ctx, int? limit) => HandleAsync(ctx, limit, config, log, server)));

    public static async Task<IResult> HandleAsync(HttpContext ctx, int? limit, AppConfig config, Logger log, WebhookServer server)
    {
        TimelineSite.NoCacheHeaders(ctx);
        if (!config.Timeline.IsServed)
            return Results.Json(new { ok = false, error = new { message = "not found" } }, statusCode: StatusCodes.Status404NotFound);
        if (!ctx.WebSockets.IsWebSocketRequest)
            return Results.Json(new { ok = false, error = new { message = "WebSocket only" } }, statusCode: StatusCodes.Status400BadRequest);

        string? password = null;
        if (ctx.Request.Headers.Origin.Count == 0 && TimelineSite.PasswordFrom(ctx.Request.Headers.Authorization.ToString()) is { } given)
        {
            if (!WebhookServer.FixedTimeEquals(given, config.Timeline.Password))
            {
                log.Warn($"Timeline live: wrong password from {ctx.Connection.RemoteIpAddress}");
                await Task.Delay(TimeSpan.FromSeconds(1), ctx.RequestAborted);
                return Results.Text("Wrong password.", statusCode: StatusCodes.Status401Unauthorized);
            }
            password = given;
        }

        if (Interlocked.Increment(ref _clients) > MaxClients)
        {
            Interlocked.Decrement(ref _clients);
            return Results.Json(new { ok = false, error = new { message = "too many live connections" } }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        try
        {
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            await ServeAsync(socket, ctx, config, log, server, password, Math.Clamp(limit ?? DefaultEntries, 1, MaxEntries));
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // The client went away; nothing to tell anyone.
        }
        finally
        {
            Interlocked.Decrement(ref _clients);
        }
        return Results.Empty;
    }

    private static async Task ServeAsync(WebSocket socket, HttpContext ctx, AppConfig config, Logger log, WebhookServer server, string? password, int limit)
    {
        var aborted = ctx.RequestAborted;
        var remote = ctx.Connection.RemoteIpAddress;

        if (password is null)
        {
            await SendAsync(socket, new { type = "auth" }, aborted);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            wait.CancelAfter(AuthTimeout);
            string? given = null;
            try { given = ReadPassword(await ReceiveTextAsync(socket, wait.Token)); }
            catch (OperationCanceledException) when (!aborted.IsCancellationRequested) { }

            if (given is null || !WebhookServer.FixedTimeEquals(given, config.Timeline.Password))
            {
                if (given is not null)
                {
                    log.Warn($"Timeline live: wrong password from {remote}");
                    await Task.Delay(TimeSpan.FromSeconds(1), aborted);
                }
                await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, given is null ? "no password" : "wrong password");
                await AwaitPeerCloseAsync(socket);
                return;
            }
            password = given;
        }

        var signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        void OnChanged() => signal.Writer.TryWrite(true);
        var timers = server.Timers;
        var timeline = server.Timeline;
        if (timers is not null) timers.Changed += OnChanged;
        if (timeline is not null) timeline.Changed += OnChanged;

        using var closed = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        var reader = DrainAsync(socket, closed);
        try
        {
            while (!closed.IsCancellationRequested)
            {
                // Turning the page off or changing its password ends sessions signed in with the old one.
                if (!config.Timeline.IsServed || !WebhookServer.FixedTimeEquals(password, config.Timeline.Password))
                {
                    await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "timeline settings changed");
                    await Task.WhenAny(reader, Task.Delay(CloseWait)); // the reader ends on the client's close
                    return;
                }

                var (entries, more) = timeline?.Query(null, null, null, null, limit) ?? (new List<TimelineEntry>(), false);
                var state = TimelineSite.State(config, server, entries, more);
                await SendAsync(socket, new
                {
                    type = "snapshot", state.Entries, state.More, state.Revision, state.Timers,
                    state.TimersEnabled, state.Health, state.Queued, state.Version,
                }, closed.Token);

                using var refresh = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
                refresh.CancelAfter(Refresh);
                try
                {
                    await signal.Reader.WaitToReadAsync(refresh.Token);
                    await Task.Delay(Debounce, closed.Token);
                    signal.Reader.TryRead(out _);
                }
                catch (OperationCanceledException) when (!closed.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        finally
        {
            if (timers is not null) timers.Changed -= OnChanged;
            if (timeline is not null) timeline.Changed -= OnChanged;
            closed.Cancel();
            await reader;
        }
        await CloseAsync(socket, WebSocketCloseStatus.NormalClosure, "bye");
    }

    /// <summary>Reads (and ignores) what the client sends, so pings and the close handshake are seen.</summary>
    private static async Task DrainAsync(WebSocket socket, CancellationTokenSource closed)
    {
        var buffer = new byte[1024];
        try
        {
            while (!closed.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, closed.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
        closed.Cancel();
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        var count = 0;
        while (true)
        {
            if (count == buffer.Length) return null; // far longer than any password message
            var result = await socket.ReceiveAsync(buffer.AsMemory(count), token);
            if (result.MessageType != WebSocketMessageType.Text) return null;
            count += result.Count;
            if (result.EndOfMessage) return Encoding.UTF8.GetString(buffer, 0, count);
        }
    }

    internal static string? ReadPassword(string? message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        try
        {
            using var doc = JsonDocument.Parse(message);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("password", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static Task SendAsync(WebSocket socket, object message, CancellationToken token) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, Json), WebSocketMessageType.Text, endOfMessage: true, token);

    /// <summary>How long a close waits for the client's reply. Returning sooner tears the connection
    /// down, and the client can lose the close message (and its reason) on the way.</summary>
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(2);

    /// <summary>Reads until the client answers a close, for when nothing else is reading.</summary>
    private static async Task AwaitPeerCloseAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(CloseWait);
        var buffer = new byte[256];
        try
        {
            while (socket.State == WebSocketState.CloseSent)
                if ((await socket.ReceiveAsync(buffer, timeout.Token)).MessageType == WebSocketMessageType.Close) break;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
    }

    private static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await socket.CloseOutputAsync(status, reason, timeout.Token); }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
    }
}
