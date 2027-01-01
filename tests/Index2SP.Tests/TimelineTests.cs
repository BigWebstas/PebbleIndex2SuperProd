using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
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
    [InlineData("../../note.m4a", "audio/mp4")]
    [InlineData("note.wav", "audio/wav")]
    [InlineData("note.html", "audio/mp4")]   // never served as anything but audio
    public async Task A_recording_is_kept_and_played_only_for_the_signed_in_page(string fileName, string type)
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        await site.PostAsync("status", audio: ([1, 2, 3], fileName));
        await site.PostAsync("status");

        var entries = (await site.EntriesAsync()).EnumerateArray().ToList();
        Assert.Equal(JsonValueKind.Null, entries[0].GetProperty("recording").ValueKind);
        Assert.Equal(Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(_dir, "recordings")))), entries[1].GetProperty("recording").GetString());
        string Address(int entry) => $"/timeline/data?view=recording&id={entries[entry].GetProperty("id").GetInt64()}";

        var reply = await site.GetAsync(Address(1), Password);
        Assert.Equal(type, reply.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await reply.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await site.GetAsync(Address(1), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await site.GetAsync(Address(0), Password)).StatusCode);

        site.Config.Timeline.KeepRecordings = false;
        await site.PostAsync("status", audio: ([1, 2, 3], fileName));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "recordings")));
    }

    [Fact]
    public async Task Entries_and_recordings_are_deleted_only_by_the_signed_in_page()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);   // timers are off, which mustn't matter
        await site.PostAsync("status", audio: ([1, 2, 3], "a.m4a"));
        await site.PostAsync("status", audio: ([1, 2, 3], "b.m4a"));
        string[] Files() => Directory.GetFiles(Path.Combine(_dir, "recordings"));
        var ids = (await site.EntriesAsync()).EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).ToList();
        string Delete(long id, string action = "delete") => $$"""{"action":"{{action}}","id":"{{id}}"}""";

        Assert.Equal(HttpStatusCode.Unauthorized, (await site.ActAsync(Delete(ids[0]), password: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await site.ActAsync(Delete(ids[0]), fromPage: false)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await site.ActAsync(Delete(999))).StatusCode);
        Assert.Equal(2, Files().Length);

        Assert.Equal(HttpStatusCode.OK, (await site.ActAsync(Delete(ids[0], "delete-recording"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await site.ActAsync(Delete(ids[0], "delete-recording"))).StatusCode);
        Assert.Single(Files());
        Assert.Equal(HttpStatusCode.OK, (await site.ActAsync(Delete(ids[1]))).StatusCode);
        Assert.Empty(Files());

        foreach (var store in new[] { site.Store, new TimelineStore(_dir, new Logger()) })
        {
            var left = Assert.Single(store.Query(null, null, null, null, 9).Entries);
            Assert.Equal(ids[0], left.Id);
            Assert.Null(left.Recording);
        }
    }

    [Fact]
    public async Task A_flood_of_rejected_webhooks_is_announced_now_and_then()
    {
        var store = new TimelineStore(_dir, new Logger()) { RejectedPause = TimeSpan.FromSeconds(1) };
        for (var i = 0; i < 50; i++) store.AddRejected("Wrong token", 90, DateTimeOffset.UtcNow);
        Assert.Equal(1, store.Changes);
        store.Add(Entry("buy milk"), 90);   // a real note never waits
        Assert.Equal(2, store.Changes);
        for (var i = 0; i < 100 && store.Changes < 3; i++) await Task.Delay(50);
        await Task.Delay(200);
        Assert.Equal(3, store.Changes);   // the rest, once, so the count shown ends up right
        Assert.Equal(50, store.Query(null, "rejected", null, null, 9).Entries[0].Rejected);
    }

    [Fact]
    public void A_recording_is_deleted_with_its_entry_and_no_other()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "recordings")).FullName;
        foreach (var name in new[] { "old.m4a", "new.m4a", "other.txt" }) File.WriteAllText(Path.Combine(folder, name), "x");
        var store = new TimelineStore(_dir, new Logger());
        var old = Entry("old", DateTimeOffset.UtcNow.AddDays(-10));
        old.Recording = "old.m4a";
        store.Add(old, 90);
        var recent = Entry("new");
        recent.Recording = "new.m4a";
        store.Add(recent, 7);
        Assert.Equal(new[] { "new.m4a", "other.txt" }, Directory.GetFiles(folder).Select(Path.GetFileName).Order());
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
    public async Task Data_includes_the_timers()
    {
        using var timers = new TimerManager(_dir, new Logger(), _ => Task.CompletedTask);
        timers.TryHandle("set a pasta timer for 20 minutes");
        await using var site = await Site.StartAsync(_dir, true, Password, timers);

        var json = await (await site.GetAsync("/timeline/data", Password)).Content.ReadAsStringAsync();
        var timer = Assert.Single(JsonDocument.Parse(json).RootElement.GetProperty("timers").EnumerateArray());
        Assert.Equal("Pasta timer", timer.GetProperty("title").GetString());
        Assert.Equal(1_200_000, timer.GetProperty("durationMs").GetInt64());
        Assert.InRange(timer.GetProperty("leftMs").GetInt64(), 1_100_000, 1_200_000);
        Assert.False(timer.GetProperty("paused").GetBoolean());
    }

    [Fact]
    public async Task Tasks_show_where_they_were_filed_and_when_a_queued_one_was_delivered()
    {
        using var fake = new FakeServices();
        await using var site = await Site.StartAsync(_dir, true, Password, configure: fake.Configure);

        await site.PostAsync("remind me to buy milk on Friday");
        fake.TasksDown = true;
        await site.PostAsync("remind me to buy milk on Friday");

        var entries = await site.EntriesAsync();
        var created = entries[1].GetProperty("actions")[0];
        Assert.Equal("Ollama (tiny)", entries[1].GetProperty("sortedBy").GetString());
        Assert.Equal("ok", created.GetProperty("state").GetString());
        Assert.Equal(new[] { "Project=Home", "Tags=Errands", "Due=2026-12-18", "Priority=High" },
            created.GetProperty("details").EnumerateArray().Select(d => $"{d.GetProperty("label")}={d.GetProperty("value")}"));
        Assert.Equal("queued", entries[0].GetProperty("actions")[0].GetProperty("state").GetString());

        site.Store.ResolveQueued("Buy milk");

        var delivered = new TimelineStore(_dir, new Logger()).Query(null, null, null, null, 1).Entries.Single().Actions.Single();
        Assert.Equal("ok", delivered.State);
        Assert.Equal("Delivered", delivered.Details!.Last().Label);
        Assert.Equal(1, site.Store.Revision);
    }

    [Fact]
    public async Task A_failed_ai_sort_is_shown()
    {
        using var fake = new FakeServices { AiDown = true };
        await using var site = await Site.StartAsync(_dir, true, Password, configure: fake.Configure);
        await site.PostAsync("buy milk");

        var entry = (await site.EntriesAsync())[0];
        Assert.True(entry.GetProperty("sortingFailed").GetBoolean());
        Assert.Equal("ok", entry.GetProperty("actions")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task Timers_are_controlled_only_by_the_signed_in_page()
    {
        using var timers = new TimerManager(_dir, new Logger(), _ => Task.CompletedTask);
        await using var site = await Site.StartAsync(_dir, true, Password, timers, c => c.Timers.Enabled = true);
        const string set = """{"action":"set","name":"Pasta","seconds":600}""";

        Assert.Equal(HttpStatusCode.Unauthorized, (await site.ActAsync(set, password: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await site.ActAsync(set, fromPage: false)).StatusCode);
        Assert.Empty(timers.Snapshot());

        Assert.Equal(HttpStatusCode.OK, (await site.ActAsync(set)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await site.ActAsync("""{"action":"pause","id":"pasta"}""")).StatusCode);
        Assert.True(Assert.Single(timers.Snapshot()).Paused);
        Assert.Equal(HttpStatusCode.OK, (await site.ActAsync("""{"action":"resume","id":"pasta"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await site.ActAsync("""{"action":"cancel","id":"pasta"}""")).StatusCode);
        Assert.Empty(timers.Snapshot());
        Assert.Equal(HttpStatusCode.NotFound, (await site.ActAsync("""{"action":"cancel","id":"pasta"}""")).StatusCode);

        foreach (var bad in new[] { "{", "null", """{"action":"set","seconds":0}""", """{"action":"set","seconds":99999999999}""", """{"action":"explode"}""" })
            Assert.Equal(HttpStatusCode.BadRequest, (await site.ActAsync(bad)).StatusCode);
    }

    [Fact]
    public async Task Timer_controls_are_refused_while_timers_are_off()
    {
        using var timers = new TimerManager(_dir, new Logger(), _ => Task.CompletedTask);
        await using var site = await Site.StartAsync(_dir, true, Password, timers);
        Assert.Equal(HttpStatusCode.Conflict, (await site.ActAsync("""{"action":"set","seconds":60}""")).StatusCode);
    }

    [Fact]
    public async Task Status_reply_lists_running_timers()
    {
        using var timers = new TimerManager(_dir, new Logger(), _ => Task.CompletedTask);
        timers.TryHandle("set a pasta timer for 20 minutes");
        await using var site = await Site.StartAsync(_dir, true, Password, timers, c => c.Timers.Enabled = true);
        await site.PostAsync("status");

        var text = (await site.EntriesAsync())[0].GetProperty("actions")[0].GetProperty("text").GetString()!;
        Assert.StartsWith("All good\nPasta timer: ", text);
        Assert.EndsWith(" left", text);
    }

    [Fact]
    public async Task Settings_are_changed_only_by_the_signed_in_page()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        Assert.Equal(HttpStatusCode.Conflict, (await site.ActAsync("""{"action":"setting","key":"timers.enabled","value":"true"}""")).StatusCode);

        var on = false;
        site.Server.Settings = () => Task.FromResult<IReadOnlyList<SettingView>>([new("timers.enabled", "Timers", "Enabled", "toggle", on ? "true" : "false")]);
        site.Server.ChangeSetting = (key, value) =>
        {
            if (key != "timers.enabled") return Task.FromResult<string?>("That setting can't be changed from here.");
            on = value == "true";
            return Task.FromResult<string?>(null);
        };
        const string change = """{"action":"setting","key":"timers.enabled","value":"true"}""";

        Assert.Equal(HttpStatusCode.Unauthorized, (await site.ActAsync(change, password: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await site.ActAsync(change, fromPage: false)).StatusCode);
        Assert.False(on);

        var reply = await site.ActAsync(change);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.True(on);
        var setting = Assert.Single(JsonDocument.Parse(await reply.Content.ReadAsStringAsync()).RootElement.GetProperty("settings").EnumerateArray());
        Assert.Equal("true", setting.GetProperty("value").GetString());

        var listed = await (await site.GetAsync("/timeline/data?view=settings", Password)).Content.ReadAsStringAsync();
        Assert.Equal("timers.enabled", JsonDocument.Parse(listed).RootElement.GetProperty("settings")[0].GetProperty("key").GetString());

        Assert.Equal(HttpStatusCode.BadRequest, (await site.ActAsync("""{"action":"setting","key":"timeline.password","value":"x"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await site.ActAsync("""{"action":"setting","key":"timers.enabled"}""")).StatusCode);
    }

    [Fact]
    public async Task Rejected_webhooks_say_why_without_storing_the_token()
    {
        await using var site = await Site.StartAsync(_dir, true, Password, configure: c => c.InboundAuthToken = "right");
        await site.PostAsync("secret note");
        await site.PostAsync("secret note", token: "wrong-one");
        await site.PostAsync("secret note", token: "wrong-one");
        await site.PostAsync("status", token: "right");

        var entries = await site.EntriesAsync();
        Assert.Equal(3, entries.GetArrayLength());
        Assert.Equal(0, entries[0].GetProperty("rejected").GetInt32());
        Assert.Equal(2, entries[1].GetProperty("rejected").GetInt32());
        Assert.Equal("Wrong token", entries[1].GetProperty("actions")[0].GetProperty("text").GetString());
        Assert.Equal("No token was sent", entries[2].GetProperty("actions")[0].GetProperty("text").GetString());
        Assert.Contains("203.0.113.9", entries[1].GetRawText());
        var saved = File.ReadAllText(Path.Combine(_dir, "timeline.jsonl"));
        Assert.DoesNotContain("wrong-one", saved);
        Assert.DoesNotContain("secret note", saved);
    }

    [Fact]
    public void A_flood_of_rejected_webhooks_stays_small_and_spares_real_history()
    {
        var store = new TimelineStore(_dir, new Logger());
        var now = DateTimeOffset.UtcNow.AddDays(-60);
        store.Add(Entry("buy milk", now), 90);
        for (var i = 0; i < 1000; i++) store.AddRejected("Wrong token", 90, now);
        Assert.Equal(1000, store.Query(null, "rejected", null, null, 9).Entries.Single().Rejected);
        Assert.True(File.ReadAllLines(Path.Combine(_dir, "timeline.jsonl")).Length < 15);
        Assert.Equal(512, new TimelineStore(_dir, new Logger()).Query(null, "rejected", null, null, 9).Entries.Single().Rejected);

        for (var hour = 2; hour < 1000; hour++) store.AddRejected("Wrong token", 90, now.AddHours(hour));
        var all = new TimelineStore(_dir, new Logger()).Query(null, null, null, null, 9999).Entries;
        Assert.InRange(all.Count(e => e.Rejected > 0), 1, TimelineStore.MaxRejected + 50);
        Assert.Equal("buy milk", all[^1].Transcription);
    }

    [Fact]
    public async Task Nothing_is_recorded_while_disabled()
    {
        await using var site = await Site.StartAsync(_dir, false, Password);
        await site.PostAsync("status");
        Assert.False(File.Exists(Path.Combine(_dir, "timeline.jsonl")));
    }

    [Fact]
    public async Task An_open_page_is_told_as_soon_as_something_changes()
    {
        using var timers = new TimerManager(_dir, new Logger(), _ => Task.CompletedTask);
        await using var site = await Site.StartAsync(_dir, true, Password, timers, c => c.Timers.Enabled = true);
        async Task<string> Changes() => JsonDocument.Parse(await (await site.GetAsync("/timeline/data", Password))
            .Content.ReadAsStringAsync()).RootElement.GetProperty("changes").GetString()!;
        Task<HttpResponseMessage> Wait(string since) => site.GetAsync($"/timeline/data?view=wait&since={since}", Password);

        Assert.Equal(HttpStatusCode.Unauthorized, (await site.GetAsync("/timeline/data?view=wait", null)).StatusCode);

        foreach (var change in new Action[] { () => site.Store.Add(Entry("buy milk"), 90), () => timers.Create("pasta", TimeSpan.FromMinutes(20)) })
        {
            var before = await Changes();
            var wait = Wait(before);
            await Task.Delay(500);
            Assert.False(wait.IsCompleted);
            change();
            Assert.Equal(HttpStatusCode.NoContent, (await wait.WaitAsync(TimeSpan.FromSeconds(10))).StatusCode);
            Assert.NotEqual(before, await Changes());
            // One that happened between loading and waiting isn't missed.
            await Wait(before).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task A_waiting_page_does_not_hold_up_a_restart()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        var wait = site.GetAsync("/timeline/data?view=wait&since=0.0", Password);
        await Task.Delay(500);
        Assert.False(wait.IsCompleted);
        await site.Server.StopAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await wait.WaitAsync(TimeSpan.FromSeconds(2))).StatusCode);
    }

    [Fact]
    public async Task Live_is_not_served_unless_the_page_is()
    {
        await using var site = await Site.StartAsync(_dir, false, Password);
        using var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => ws.ConnectAsync(site.Live, CancellationToken.None));
        Assert.Equal(HttpStatusCode.NotFound, ws.HttpStatusCode);
    }

    [Fact]
    public async Task Live_rejects_a_wrong_header_password()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        using var ws = Live("wrong password!");
        ws.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => ws.ConnectAsync(site.Live, CancellationToken.None));
        Assert.Equal(HttpStatusCode.Unauthorized, ws.HttpStatusCode);
    }

    [Fact]
    public async Task Live_pushes_a_snapshot_whenever_a_timer_or_the_timeline_changes()
    {
        using var timers = new TimerManager(_dir, new Logger(), _ => Task.CompletedTask);
        await using var site = await Site.StartAsync(_dir, true, Password, timers, c => c.Timers.Enabled = true);
        using var ws = Live(Password);
        await ws.ConnectAsync(site.Live, CancellationToken.None);

        var first = await ReceiveAsync(ws);
        Assert.Equal("snapshot", first.GetProperty("type").GetString());
        Assert.Empty(first.GetProperty("timers").EnumerateArray());
        Assert.True(first.GetProperty("timersEnabled").GetBoolean());

        timers.Create("pasta", TimeSpan.FromMinutes(20));
        var timer = Assert.Single((await ReceiveAsync(ws)).GetProperty("timers").EnumerateArray());
        Assert.Equal("Pasta timer", timer.GetProperty("title").GetString());
        Assert.InRange(timer.GetProperty("leftMs").GetInt64(), 1_100_000, 1_200_000);

        Assert.True(timers.Control(timer.GetProperty("id").GetString(), TimerAction.Pause));
        Assert.True(Assert.Single((await ReceiveAsync(ws)).GetProperty("timers").EnumerateArray()).GetProperty("paused").GetBoolean());

        site.Store.Add(Entry("buy milk"), 90);
        var entry = Assert.Single((await ReceiveAsync(ws)).GetProperty("entries").EnumerateArray());
        Assert.Equal("buy milk", entry.GetProperty("transcription").GetString());
    }

    [Fact]
    public async Task The_page_address_is_also_the_live_feed()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://{site.Live.Authority}/timeline"), CancellationToken.None);
        Assert.Equal("auth", (await ReceiveAsync(ws)).GetProperty("type").GetString());
        await SendAsync(ws, "{\"password\":\"" + Password + "\"}");
        Assert.Equal("snapshot", (await ReceiveAsync(ws)).GetProperty("type").GetString());

        Assert.Equal(HttpStatusCode.OK, (await site.GetAsync("/timeline", Password)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await site.GetAsync("/timeline", null)).StatusCode);
    }

    [Fact]
    public async Task Live_ignores_the_header_from_a_browser_and_asks_for_the_password()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        using var ws = Live(Password);
        ws.Options.SetRequestHeader("Origin", "https://evil.example");
        await ws.ConnectAsync(site.Live, CancellationToken.None);
        Assert.Equal("auth", (await ReceiveAsync(ws)).GetProperty("type").GetString());

        await SendAsync(ws, "{\"password\":\"" + Password + "\"}");
        Assert.Equal("snapshot", (await ReceiveAsync(ws)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task Live_closes_on_a_wrong_password_message()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        using var ws = Live(null);
        await ws.ConnectAsync(site.Live, CancellationToken.None);
        Assert.Equal("auth", (await ReceiveAsync(ws)).GetProperty("type").GetString());

        await SendAsync(ws, "{\"password\":\"wrong password!\"}");
        var buffer = new byte[256];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await ws.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, ws.CloseStatus);
    }

    [Fact]
    public async Task Live_closes_when_the_password_changes()
    {
        await using var site = await Site.StartAsync(_dir, true, Password);
        using var ws = Live(Password);
        await ws.ConnectAsync(site.Live, CancellationToken.None);
        await ReceiveAsync(ws);

        site.Config.Timeline.Password = "a different long password";
        site.Store.Add(Entry("nudge"), 90);
        var buffer = new byte[256];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal(WebSocketMessageType.Close, (await ws.ReceiveAsync(buffer, timeout.Token)).MessageType);
    }

    [Theory]
    [InlineData("{\"password\":\"hunter2\"}", "hunter2")]
    [InlineData("{\"password\":2}", null)]
    [InlineData("[\"hunter2\"]", null)]
    [InlineData("not json", null)]
    [InlineData("", null)]
    public void Live_reads_the_password_message(string message, string? expected) =>
        Assert.Equal(expected, TimelineLive.ReadPassword(message));

    private static ClientWebSocket Live(string? password)
    {
        var ws = new ClientWebSocket();
        if (password is not null)
            ws.Options.SetRequestHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("me:" + password)));
        return ws;
    }

    private static async Task<JsonElement> ReceiveAsync(ClientWebSocket ws)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, timeout.Token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            message.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return JsonDocument.Parse(message.ToArray()).RootElement.Clone();
    }

    private static Task SendAsync(ClientWebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    private sealed class Site(WebhookServer server, HttpClient http, AppConfig config) : IAsyncDisposable
    {
        public static async Task<Site> StartAsync(string dir, bool enabled, string password, TimerManager? timers = null, Action<AppConfig>? configure = null)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var config = new AppConfig { Port = port, Timeline = new() { Enabled = enabled, Password = password } };
            configure?.Invoke(config);
            var log = new Logger();
            var server = new WebhookServer(config, log, new CaptureTagResolver(config.SuperProductivity, log), new Outbox(dir, log),
                new AiTaskClassifier(config.AiClassifier, log))
            {
                Timeline = new TimelineStore(dir, log), StatusReport = () => "All good", Timers = timers,
            };
            await server.StartAsync();
            return new Site(server, new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") }, config);
        }

        public Task<HttpResponseMessage> ActAsync(string json, string? password = Password, bool fromPage = true)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/timeline/data") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (password is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("me:" + password)));
            if (fromPage) request.Headers.Add("X-Index2SP-Action", "1");
            return http.SendAsync(request);
        }

        public TimelineStore Store => server.Timeline!;
        public AppConfig Config => config;
        public Uri Live => new($"ws://{http.BaseAddress!.Authority}{TimelineLive.Path}");
        public WebhookServer Server => server;

        public async Task<JsonElement> EntriesAsync()
        {
            var json = await (await GetAsync("/timeline/data", Password)).Content.ReadAsStringAsync();
            return JsonDocument.Parse(json).RootElement.GetProperty("entries");
        }

        public Task<HttpResponseMessage> GetAsync(string path, string? password)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (password is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("me:" + password)));
            return http.SendAsync(request);
        }

        public Task PostAsync(string transcription, string? token = null, (byte[] Bytes, string FileName)? audio = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/pebble")
            {
                Content = new MultipartFormDataContent
                {
                    { new StringContent(transcription), "transcription" }, { new StringContent("ring"), "client" },
                },
            };
            if (audio is { } file) ((MultipartFormDataContent)request.Content).Add(new ByteArrayContent(file.Bytes), "audio", file.FileName);
            request.Headers.Add("X-Forwarded-For", "198.51.100.1, 203.0.113.9:4711");
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return http.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            http.Dispose();
            await server.DisposeAsync();
        }
    }

    /// <summary>Super Productivity and Ollama on one port.</summary>
    private sealed class FakeServices : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _url;
        public bool TasksDown { get; set; }
        public bool AiDown { get; set; }

        public FakeServices()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            _url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
            probe.Stop();
            _listener.Prefixes.Add(_url + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch (Exception) { return; }
                    var (status, reply) = ctx.Request.Url!.AbsolutePath switch
                    {
                        "/projects" => (200, """{"ok":true,"data":[{"id":"p1","title":"Home"}]}"""),
                        "/tags" => (200, """{"ok":true,"data":[{"id":"t1","title":"Errands"}]}"""),
                        "/tasks" when !TasksDown => (200, """{"ok":true,"data":{"id":"new"}}"""),
                        "/api/chat" when !AiDown => (200, """
                            {"message":{"tool_calls":[{"function":{"name":"classify","arguments":{"projectId":"p1","tagIds":["t1"],
                            "taskTitle":"Buy milk","priority":"high","isCalendarEvent":true,"eventTitle":"Buy milk",
                            "eventStart":"2026-12-18T00:00:00Z","eventAllDay":true}}}]}}
                            """),
                        _ => (503, ""),
                    };
                    ctx.Response.StatusCode = status;
                    ctx.Response.Close(Encoding.UTF8.GetBytes(reply), willBlock: false);
                }
            });
        }

        public void Configure(AppConfig config)
        {
            config.SuperProductivity.BaseUrl = _url;
            config.AiClassifier.Enabled = true;
            config.AiClassifier.Provider = "ollama";
            config.AiClassifier.OllamaBaseUrl = _url;
            config.AiClassifier.OllamaModel = "tiny";
        }

        public void Dispose() => _listener.Close();
    }
}
