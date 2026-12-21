using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Index2SP.Tests;

public sealed class TelegramClientTests : IDisposable
{
    private readonly FakeTelegram _telegram = new();
    private readonly List<TimeSpan> _waits = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("index2sp-telegram").FullName;

    public void Dispose()
    {
        _telegram.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private TelegramClient Client(int timeoutSeconds = 8) =>
        new(new AppConfig.TelegramConfig { BotToken = "1:x", TimeoutSeconds = timeoutSeconds }, _telegram.Url,
            (wait, _) => { lock (_waits) _waits.Add(wait); return Task.CompletedTask; });

    private static readonly TimeSpan[] Retries = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    [Fact]
    public async Task Retries_through_network_and_server_errors()
    {
        _telegram.Replies.Enqueue((502, "<html>Bad Gateway</html>"));
        _telegram.Replies.Enqueue((500, """{"ok":false,"description":"Internal Server Error"}"""));
        using var client = Client();

        await client.SendMessageWithRetriesAsync("42", "Webhook Received, Task Created", Retries);

        Assert.Equal(3, _telegram.Requests);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)], _waits);
        Assert.Contains("Webhook Received, Task Created", _telegram.Delivered.Single());
    }

    [Fact]
    public async Task A_rate_limit_waits_as_long_as_telegram_asks_up_to_a_minute()
    {
        _telegram.Replies.Enqueue((429, """{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 7","parameters":{"retry_after":7}}"""));
        _telegram.Replies.Enqueue((429, """{"ok":false,"error_code":429,"parameters":{"retry_after":3600}}"""));
        using var client = Client();

        await client.SendMessageWithRetriesAsync("42", "hi", Retries);

        Assert.Equal([TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(60)], _waits);
        Assert.Single(_telegram.Delivered);
    }

    [Fact]
    public async Task A_bad_chat_or_token_is_not_retried()
    {
        _telegram.Replies.Enqueue((400, """{"ok":false,"error_code":400,"description":"Bad Request: chat not found"}"""));
        using var client = Client();

        var ex = await Assert.ThrowsAsync<TelegramApiException>(() => client.SendMessageWithRetriesAsync("42", "hi", Retries));

        Assert.False(ex.Transient);
        Assert.Contains("chat not found", ex.Message);
        Assert.Equal(1, _telegram.Requests);
        Assert.Empty(_waits);
    }

    [Fact]
    public async Task Gives_up_with_the_last_error_when_the_retries_run_out()
    {
        for (var i = 0; i < 10; i++) _telegram.Replies.Enqueue((503, "down"));
        using var client = Client();

        var ex = await Assert.ThrowsAsync<TelegramApiException>(() => client.SendMessageWithRetriesAsync("42", "hi", Retries));

        Assert.True(ex.Transient);
        Assert.Equal(4, _telegram.Requests);
        Assert.Equal(Retries, _waits);
    }

    [Fact]
    public async Task A_timeout_is_retried()
    {
        _telegram.Replies.Enqueue((-1, ""));   // never answers
        using var client = Client(timeoutSeconds: 1);

        await client.SendMessageWithRetriesAsync("42", "hi", Retries);

        Assert.Equal([TimeSpan.FromSeconds(2)], _waits);
        Assert.Single(_telegram.Delivered);
    }

    [Fact]
    public async Task Webhook_receipt_survives_a_telegram_hiccup_without_holding_up_the_reply()
    {
        for (var i = 0; i < 2; i++) _telegram.Replies.Enqueue((502, "Bad Gateway"));
        _telegram.Hold = TimeSpan.FromSeconds(1);   // every Telegram answer is slow

        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var config = new AppConfig
        {
            Port = port,
            Telegram = new() { Enabled = true, BotToken = "1:x" },
            WebhookReceipt = new() { Enabled = true, ChatId = "42" },
        };
        var log = new Logger();
        await using var server = new WebhookServer(config, log, new CaptureTagResolver(config.SuperProductivity, log), new Outbox(_dir, log),
            new AiTaskClassifier(config.AiClassifier, log))
        {
            StatusReport = () => "All good",
            TelegramFactory = c => new TelegramClient(c, _telegram.Url, (_, _) => Task.CompletedTask),
        };
        await server.StartAsync();

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        var started = DateTime.UtcNow;
        var reply = await http.PostAsync("/pebble", new MultipartFormDataContent { { new StringContent("status"), "transcription" } });
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1), "the reply waited for Telegram");

        Assert.Contains("Webhook Received, Status", await _telegram.NextDeliveredAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(3, _telegram.Requests);
    }

    /// <summary>Answers sendMessage with queued (status, body) replies, then 200 ok. Status -1 never answers.</summary>
    private sealed class FakeTelegram : IDisposable
    {
        private readonly HttpListener _listener = new();
        private int _requests;
        public string Url { get; }
        public ConcurrentQueue<(int Status, string Body)> Replies { get; } = new();
        public BlockingCollection<string> DeliveredQueue { get; } = new();
        public List<string> Delivered { get; } = new();
        public TimeSpan Hold { get; set; }
        public int Requests => _requests;

        public FakeTelegram()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/bot1:x/";
            probe.Stop();
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public Task<string> NextDeliveredAsync(TimeSpan timeout) =>
            Task.Run(() => DeliveredQueue.TryTake(out var m, timeout) ? m : throw new TimeoutException("nothing delivered"));

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { return; }
                _ = Task.Run(async () =>
                {
                    Interlocked.Increment(ref _requests);
                    var body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
                    if (Hold > TimeSpan.Zero) await Task.Delay(Hold);
                    var (status, reply) = Replies.TryDequeue(out var queued) ? queued : (200, """{"ok":true,"result":{}}""");
                    if (status == -1) return;   // let the client time out
                    if (status == 200) { lock (Delivered) Delivered.Add(body); DeliveredQueue.Add(body); }
                    ctx.Response.StatusCode = status;
                    ctx.Response.ContentType = "application/json";
                    var bytes = Encoding.UTF8.GetBytes(reply);
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                });
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
        }
    }
}
