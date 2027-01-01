using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Index2SP;

/// <summary>
/// The password-protected timeline page at /timeline: history, service health, timer controls and settings. Voice notes are private and a
/// reverse proxy makes every visitor look local, so nothing is served until a password is set.
/// </summary>
internal static class TimelineSite
{
    public const string Path = "/timeline";
    private const int MaxPageSize = 200;

    private static readonly Lazy<string> Page = new(() =>
    {
        using var stream = typeof(TimelineSite).Assembly.GetManifestResourceStream("timeline.html")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    /// <summary>Settings are read per request, so tray changes apply without restarting the listener.</summary>
    public static void Map(WebApplication app, AppConfig config, Logger log, WebhookServer server)
    {
        app.MapGet(Path, (Delegate)(async (HttpContext ctx, int? limit) =>
        {
            // One address for both: browsers get the page, WebSocket clients the live feed, which
            // signs in its own way (a browser can't send the password header on a WebSocket).
            if (ctx.WebSockets.IsWebSocketRequest) return await TimelineLive.HandleAsync(ctx, limit, config, log, server);
            if (await DenyAsync(ctx, config, log) is { } denied) return denied;
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            ctx.Response.Headers.ContentSecurityPolicy =
                $"default-src 'none'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; connect-src 'self'; img-src data:; media-src blob:; " +
                "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            return Results.Content(Page.Value.Replace("{{nonce}}", nonce), "text/html; charset=utf-8");
        }));

        app.MapGet(Path + "/data", (Delegate)(async (HttpContext ctx, string? q, string? kind, long? before, long? after, int? limit, string? view, string? since, long? id) =>
        {
            if (await DenyAsync(ctx, config, log) is { } denied) return denied;
            if (view == "settings") return await SettingsAsync(server);
            if (view == "recording")
                return server.Timeline?.FindRecording(id ?? 0) is { } recording
                    ? Results.File(recording.Path, recording.MediaType)
                    : Fail(StatusCodes.Status404NotFound, "That recording is gone.");
            if (view == "wait") return await WaitAsync(ctx, server, since);
            var changes = ChangesOf(server); // before the query, so a change during it isn't missed
            var (entries, more) = server.Timeline is { } s
                ? s.Query(q, kind, before, after, Math.Clamp(limit ?? 50, 1, MaxPageSize))
                : (new List<TimelineEntry>(), false);
            return Results.Json(State(config, server, entries, more) with { Changes = changes });
        }));

        // Shares /data's address so existing reverse-proxy rules already let it through.
        app.MapPost(Path + "/data", (Delegate)(async (HttpContext ctx) =>
        {
            if (await DenyAsync(ctx, config, log) is { } denied) return denied;
            // The browser attaches the password to requests other sites make too, but those can't
            // add a custom header without a CORS preflight, which is never granted here.
            if (ctx.Request.Headers[ActionHeader].Count == 0) return Fail(StatusCodes.Status403Forbidden, "not from the timeline page");

            ActionRequest? request;
            try { request = await ctx.Request.ReadFromJsonAsync<ActionRequest>(ctx.RequestAborted); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { request = null; }

            if (request?.Action == "setting")
            {
                if (server.ChangeSetting is not { } change) return Fail(StatusCodes.Status409Conflict, "Settings can only be changed while the tray app is running.");
                if (string.IsNullOrEmpty(request.Key) || request.Value is null) return Fail(StatusCodes.Status400BadRequest, "Which setting, and to what?");
                log.Info($"Timeline: setting {request.Key} = {request.Value} from {ctx.Connection.RemoteIpAddress}");
                if (await change(request.Key, request.Value) is { } why) return Fail(StatusCodes.Status400BadRequest, why);
                return await SettingsAsync(server);
            }

            if (request?.Action is "delete" or "delete-recording")
            {
                var recordingOnly = request.Action == "delete-recording";
                try
                {
                    if (!long.TryParse(request.Id, out var entry) || server.Timeline?.Delete(entry, recordingOnly) != true)
                        return Fail(StatusCodes.Status404NotFound, "That has already been deleted.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.Warn($"Timeline: could not delete entry {request.Id}: {ex.Message}");
                    return Fail(StatusCodes.Status500InternalServerError, "Couldn’t delete it from the disk. Try again.");
                }
                log.Info($"Timeline: {(recordingOnly ? "recording of entry" : "entry")} {request.Id} deleted from {ctx.Connection.RemoteIpAddress}");
                return Results.Json(new { ok = true });
            }

            if (!TimersOn(config, server)) return Fail(StatusCodes.Status409Conflict, "Timers are turned off in the tray.");
            var timers = server.Timers!;
            switch (request?.Action)
            {
                case "set":
                    if (request.Seconds < 1 || request.Seconds > TimerManager.MaxDuration.TotalSeconds ||
                        !timers.Create(request.Name, TimeSpan.FromSeconds(request.Seconds)))
                        return Fail(StatusCodes.Status400BadRequest, "A timer has to be between 1 second and 7 days.");
                    break;
                case "pause" or "resume" or "cancel":
                    var action = request.Action switch { "pause" => TimerAction.Pause, "resume" => TimerAction.Resume, _ => TimerAction.Stop };
                    if (!timers.Control(request.Id, action)) return Fail(StatusCodes.Status404NotFound, "That timer has already ended.");
                    break;
                default:
                    return Fail(StatusCodes.Status400BadRequest, "unknown action");
            }
            return Results.Json(new { timers = timers.Snapshot() });
        }));
    }

    /// <summary>What /data returns and /live pushes: one shape, so a client can use either.</summary>
    internal static TimelineState State(AppConfig config, WebhookServer server, List<TimelineEntry> entries, bool more) => new(
        entries, more, server.Timeline?.Revision ?? 0,
        server.Timers?.Snapshot() ?? new(), TimersOn(config, server),
        server.Health?.Invoke() ?? Array.Empty<ServiceHealth>(),
        server.QueuedTasks, AppInfo.Version);

    internal sealed record TimelineState(List<TimelineEntry> Entries, bool More, int Revision, List<TimerStatus> Timers,
        bool TimersEnabled, IReadOnlyList<ServiceHealth> Health, int Queued, string Version, string? Changes = null);

    /// <summary>Under the 30 s that some proxies allow a silent request.</summary>
    internal static TimeSpan WaitLimit = TimeSpan.FromSeconds(25);

    private static string ChangesOf(WebhookServer server) => $"{server.Timeline?.Changes ?? 0}.{server.Timers?.Changes ?? 0}";

    /// <summary>Answers once a timer or the timeline is no longer as it was at <paramref name="since"/>,
    /// or after <see cref="WaitLimit"/>; either way the page then asks for the data. The page waits like
    /// this rather than on /live because a browser can't send its saved password over a WebSocket.</summary>
    private static async Task<IResult> WaitAsync(HttpContext ctx, WebhookServer server, string? since)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged() => changed.TrySetResult();
        var timers = server.Timers;
        var timeline = server.Timeline;
        // A waiting page mustn't hold up a listener restart.
        var stopping = ctx.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, stopping);
        ended.CancelAfter(WaitLimit);
        if (timers is not null) timers.Changed += OnChanged;
        if (timeline is not null) timeline.Changed += OnChanged;
        try
        {
            if (ChangesOf(server) == since) await changed.Task.WaitAsync(ended.Token);
            await Task.Delay(TimelineLive.Debounce, ended.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (timers is not null) timers.Changed -= OnChanged;
            if (timeline is not null) timeline.Changed -= OnChanged;
        }
        return Results.NoContent();
    }

    private const string ActionHeader = "X-Index2SP-Action";

    private sealed record ActionRequest(string? Action, string? Id = null, string? Name = null, long Seconds = 0, string? Key = null, string? Value = null);

    private static async Task<IResult> SettingsAsync(WebhookServer server) =>
        Results.Json(new { settings = server.Settings is { } list ? await list() : Array.Empty<SettingView>() });

    private static bool TimersOn(AppConfig config, WebhookServer server) => config.Timers.Enabled && server.Timers is not null;

    private static IResult Fail(int status, string message) =>
        Results.Json(new { ok = false, error = new { message } }, statusCode: status);

    internal static void NoCacheHeaders(HttpContext ctx)
    {
        var headers = ctx.Response.Headers;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Robots-Tag"] = "noindex, nofollow";
    }

    private static async Task<IResult?> DenyAsync(HttpContext ctx, AppConfig config, Logger log)
    {
        NoCacheHeaders(ctx);
        var headers = ctx.Response.Headers;

        if (!config.Timeline.IsServed)
            return Results.Json(new { ok = false, error = new { message = "not found" } }, statusCode: StatusCodes.Status404NotFound);

        var authorization = ctx.Request.Headers.Authorization.ToString();
        if (PasswordFrom(authorization) is { } given)
        {
            if (WebhookServer.FixedTimeEquals(given, config.Timeline.Password)) return null;
            log.Warn($"Timeline: wrong password from {ctx.Connection.RemoteIpAddress}");
            await Task.Delay(TimeSpan.FromSeconds(1), ctx.RequestAborted);
        }

        headers.WWWAuthenticate = "Basic realm=\"Index2SP timeline\", charset=\"UTF-8\"";
        return Results.Text("Sign in with any user name and the timeline password.", statusCode: StatusCodes.Status401Unauthorized);
    }

    /// <summary>The password from an HTTP Basic header; the user name is ignored.</summary>
    internal static string? PasswordFrom(string authorization)
    {
        if (!authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(authorization["Basic ".Length..].Trim()));
            var colon = pair.IndexOf(':');
            return colon < 0 ? null : pair[(colon + 1)..];
        }
        catch (FormatException) { return null; }
    }
}
