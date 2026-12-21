using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Index2SP;

/// <summary>
/// Thin client for the Telegram Bot API. Used only as a fixed-destination notifier — web-search
/// summaries, webhook receipts and timer messages — never for the general "send a message to X"
/// feature, which stays on Beeper since it needs recipient search across whatever chats already exist.
/// </summary>
public sealed class TelegramClient : IDisposable
{
    /// <summary>For messages sent in the background (receipts, timers): about a minute of retries,
    /// enough to ride out a dropped connection or a Telegram hiccup.</summary>
    public static readonly TimeSpan[] BackgroundRetries =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    /// <summary>For a message something is waiting on: a couple of quick retries only.</summary>
    public static readonly TimeSpan[] QuickRetries = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    /// <summary>Telegram's own "retry after" for a rate limit is followed only up to this long.</summary>
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public TelegramClient(AppConfig.TelegramConfig config) : this(config, null, null) { }

    /// <param name="baseUrl">Tests point this at a fake server; normally api.telegram.org.</param>
    /// <param name="delay">Tests skip the waits between retries.</param>
    internal TelegramClient(AppConfig.TelegramConfig config, string? baseUrl, Func<TimeSpan, CancellationToken, Task>? delay)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = new Uri(baseUrl ?? $"https://api.telegram.org/bot{config.BotToken}/"),
            Timeout = TimeSpan.FromSeconds(config.TimeoutSeconds),
        };
        _delay = delay ?? Task.Delay;
    }

    public async Task SendMessageAsync(string chatId, string text, CancellationToken ct = default)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await _http.PostAsJsonAsync("sendMessage", new { chat_id = chatId, text }, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new TelegramApiException($"Cannot reach Telegram: {ex.Message}", transient: true);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TelegramApiException($"Telegram didn't answer within {_http.Timeout.TotalSeconds:0} s", transient: true);
        }

        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            JsonElement root = default;
            try { root = JsonSerializer.Deserialize<JsonElement>(body); }
            catch (JsonException) { /* an HTML error page from a proxy or outage */ }

            if (!resp.IsSuccessStatusCode)
            {
                var status = (int)resp.StatusCode;
                TimeSpan? retryAfter = root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var ra) && ra.TryGetInt32(out var secs)
                    ? TimeSpan.FromSeconds(secs) : null;
                // A rate limit or a Telegram-side failure can pass; a bad token or chat id never will.
                var transient = resp.StatusCode == HttpStatusCode.TooManyRequests || status >= 500;
                throw new TelegramApiException($"Telegram returned HTTP {status}: {Truncate(body)}", transient, retryAfter);
            }

            if (!(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True))
            {
                var desc = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("description", out var d) ? d.GetString() : "unknown error";
                throw new TelegramApiException($"Telegram rejected the message: {desc}");
            }
        }
    }

    /// <summary>
    /// <see cref="SendMessageAsync"/>, tried again after each of <paramref name="retries"/> when the
    /// failure can pass (network, timeout, rate limit, Telegram error). A rate limit waits as long as
    /// Telegram asks, up to a minute. Throws the last failure once the retries run out.
    /// A timeout can mean Telegram did get the message, so a retry after one may arrive twice.
    /// </summary>
    public async Task SendMessageWithRetriesAsync(string chatId, string text, IReadOnlyList<TimeSpan> retries,
        Logger? log = null, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await SendMessageAsync(chatId, text, ct);
                if (attempt > 0) log?.Info($"Telegram message sent on attempt {attempt + 1}");
                return;
            }
            catch (TelegramApiException ex) when (ex.Transient && attempt < retries.Count)
            {
                var wait = ex.RetryAfter is { } asked ? (asked > MaxRetryAfter ? MaxRetryAfter : asked) : retries[attempt];
                log?.Warn($"Could not send Telegram message ({ex.Message}) — retrying in {wait.TotalSeconds:0} s ({attempt + 1}/{retries.Count})");
                await _delay(wait, ct);
            }
        }
    }

    /// <summary>Probes the bot token via getMe.</summary>
    public async Task<string> TestAsync(CancellationToken ct = default)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await _http.GetAsync("getMe", ct);
        }
        catch (HttpRequestException)
        {
            throw new TelegramApiException("Cannot reach api.telegram.org.");
        }

        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new TelegramApiException($"Telegram rejected the bot token (HTTP {(int)resp.StatusCode} on getMe).");

            var root = JsonSerializer.Deserialize<JsonElement>(body);
            var username = root.TryGetProperty("result", out var r) && r.TryGetProperty("username", out var u)
                ? u.GetString()
                : null;
            return $"OK — Telegram bot reachable{(string.IsNullOrEmpty(username) ? "" : $" (@{username})")}";
        }
    }

    private static string Truncate(string s) => s.Length > 300 ? s[..300] + "…" : s;

    public void Dispose() => _http.Dispose();
}

/// <param name="transient">True when trying again later could work.</param>
/// <param name="retryAfter">How long Telegram asked us to wait, for a rate limit.</param>
public sealed class TelegramApiException(string message, bool transient = false, TimeSpan? retryAfter = null) : Exception(message)
{
    public bool Transient { get; } = transient;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
