using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Index2SP;

/// <summary>
/// The password-protected, read-only timeline page at /timeline. Voice notes are private and a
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
    public static void Map(WebApplication app, AppConfig config, Logger log, Func<TimelineStore?> store, Func<TimerManager?> timers)
    {
        app.MapGet(Path, (Delegate)(async (HttpContext ctx) =>
        {
            if (await DenyAsync(ctx, config, log) is { } denied) return denied;
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            ctx.Response.Headers.ContentSecurityPolicy =
                $"default-src 'none'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; connect-src 'self'; img-src data:; " +
                "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            return Results.Content(Page.Value.Replace("{{nonce}}", nonce), "text/html; charset=utf-8");
        }));

        app.MapGet(Path + "/data", (Delegate)(async (HttpContext ctx, string? q, string? kind, long? before, long? after, int? limit) =>
        {
            if (await DenyAsync(ctx, config, log) is { } denied) return denied;
            var (entries, more) = store() is { } s
                ? s.Query(q, kind, before, after, Math.Clamp(limit ?? 50, 1, MaxPageSize))
                : (new List<TimelineEntry>(), false);
            return Results.Json(new { entries, more, revision = store()?.Revision ?? 0, timers = timers()?.Snapshot() ?? new() });
        }));
    }

    private static async Task<IResult?> DenyAsync(HttpContext ctx, AppConfig config, Logger log)
    {
        var headers = ctx.Response.Headers;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Robots-Tag"] = "noindex, nofollow";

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
