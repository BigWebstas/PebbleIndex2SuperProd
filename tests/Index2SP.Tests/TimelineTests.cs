using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Index2SP.Tests;

public class TimelineTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly string _dir = Directory.CreateTempSubdirectory("index2sp-timeline").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static TimelineEntry Entry(string text, DateTimeOffset? at = null, params TimelineAction[] actions) =>
        new() { At = at ?? DateTimeOffset.UtcNow, Transcription = text, Actions = actions.ToList() };

    [Fact]
    public void Store_pages_filters_and_survives_a_restart()
    {
        var store = new TimelineStore(_dir, new Logger());
        store.Add(Entry("buy milk", null, new TimelineAction("task", "Buy milk", "ok")), 90);
        store.Add(Entry("text abbie", null, new TimelineAction("message", "No chat found", "failed")), 90);
        store.Add(Entry("pasta timer", null, new TimelineAction("timer", "Pasta timer set", "ok")), 90);
        File.AppendAllText(Path.Combine(_dir, "timeline.jsonl"), "{\"id\":4,\"trans");

        store = new TimelineStore(_dir, new Logger());
        var (page, more) = store.Query(null, null, null, null, 2);
        Assert.Equal(new[] { "pasta timer", "text abbie" }, page.Select(e => e.Transcription));
        Assert.True(more);
        Assert.Equal("buy milk", Assert.Single(store.Query(null, null, page[^1].Id, null, 2).Entries).Transcription);
        Assert.Equal("pasta timer", Assert.Single(store.Query(null, null, null, page[1].Id, 2).Entries).Transcription);
        Assert.Equal("text abbie", Assert.Single(store.Query(null, "failed", null, null, 9).Entries).Transcription);
        Assert.Equal("buy milk", Assert.Single(store.Query("MILK", "task", null, null, 9).Entries).Transcription);
    }

    [Fact]
    public void Store_drops_entries_past_retention()
    {
        var store = new TimelineStore(_dir, new Logger());
        store.Add(Entry("old", DateTimeOffset.UtcNow.AddDays(-10)), 90);
        store.Add(Entry("new"), 7);
        Assert.Equal("new", Assert.Single(new TimelineStore(_dir, new Logger()).Query(null, null, null, null, 9).Entries).Transcription);
    }

    [Theory]
    [InlineData(false, Password)]
    [InlineData(true, "")]
    [InlineData(true, "short")]
    public async Task Page_is_not_served_unless_enabled_with_a_real_password(bool enabled, string password)
    {
        await using var site = await Site.StartAsync(_dir, enabled, password);
        Assert.Equal(HttpStatusCode.NotFound, (await site.GetAsync("/timeline", password)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await site.GetAsync("/timeline/data", password)).StatusCode);
    }

    [Fact]
    public async Task Page_and_data_need_the_password()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        foreach (var path in new[] { "/timeline", "/timeline/data" })
        {
            var anonymous = await site.GetAsync(path, null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal("Basic", anonymous.Headers.WwwAuthenticate.Single().Scheme);
            Assert.Equal(HttpStatusCode.Unauthorized, (await site.GetAsync(path, "wrong password!")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(path, Password)).StatusCode);
        }
        var html = await (await site.GetAsync("/timeline", Password)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("{{nonce}}", html);
    }

    [Fact]
    public async Task Webhooks_are_recorded_with_what_they_did()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        await site.PostAsync("status");
        await site.PostAsync("");

        var json = await (await site.GetAsync("/timeline/data", Password)).Content.ReadAsStringAsync();
        var entries = JsonDocument.Parse(json).RootElement.GetProperty("entries");
        Assert.Equal(2, entries.GetArrayLength());
        Assert.True(entries[0].GetProperty("failed").GetBoolean());
        Assert.Equal("error", entries[0].GetProperty("actions")[0].GetProperty("kind").GetString());
        Assert.Equal("status", entries[1].GetProperty("transcription").GetString());
        Assert.Equal("All good", entries[1].GetProperty("actions")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Nothing_is_recorded_while_disabled()
    {
        await using var site = await Site.StartAsync(_dir, false, Password);
        await site.PostAsync("status");
        Assert.False(File.Exists(Path.Combine(_dir, "timeline.jsonl")));
    }

    private sealed class Site(WebhookServer server, HttpClient http) : IAsyncDisposable
    {
        public static async Task<Site> StartAsync(string dir, bool enabled, string password)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var config = new AppConfig { Port = port, Timeline = new() { Enabled = enabled, Password = password } };
            var log = new Logger();
            var server = new WebhookServer(config, log, null!, null!, null!)
            {
                Timeline = new TimelineStore(dir, log), StatusReport = () => "All good",
            };
            await server.StartAsync();
            return new Site(server, new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") });
        }

        public Task<HttpResponseMessage> GetAsync(string path, string? password)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (password is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("me:" + password)));
            return http.SendAsync(request);
        }

        public Task PostAsync(string transcription) => http.PostAsync("/pebble", new MultipartFormDataContent
        {
            { new StringContent(transcription), "transcription" }, { new StringContent("ring"), "client" },
        });

        public async ValueTask DisposeAsync()
        {
            http.Dispose();
            await server.DisposeAsync();
        }
    }
}
