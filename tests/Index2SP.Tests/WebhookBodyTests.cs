using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Index2SP.Tests;

public class WebhookBodyTests
{
    // The shapes the Pebble app builds in IndexWebhookApi.kt.
    private const string Multipart =
        "--B\r\nContent-Disposition: form-data; name=\"audio\"; filename=\"abc.m4a\"\r\nContent-Type: audio/mp4\r\n\r\n\u0001\u0002\u0003\r\n" +
        "--B\r\nContent-Disposition: form-data; name=\"transcription\"\r\n\r\nhello \"world\"\r\n" +
        "--B\r\nContent-Disposition: form-data; name=\"recordedAt\"\r\n\r\n1700000000000\r\n" +
        "--B\r\nContent-Disposition: form-data; name=\"latitude\"\r\n\r\n51.507\r\n" +
        "--B\r\nContent-Disposition: form-data; name=\"longitude\"\r\n\r\n-0.128\r\n" +
        "--B\r\nContent-Disposition: form-data; name=\"client\"\r\n\r\nring\r\n--B--\r\n";
    private const string Json =
        """{"audio":"AQID","filename":"abc.m4a","audioContentType":"audio/mp4","transcription":"hello \"world\"","recordedAt":1700000000000,"latitude":51.507,"longitude":-0.128,"client":"ring"}""";

    private static Task<WebhookBody> ReadAsync(string body, string contentType = "application/json")
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = contentType;
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        Assert.True(WebhookBody.IsSupported(request));
        return WebhookBody.ReadAsync(request, CancellationToken.None);
    }

    [Theory]
    [InlineData("multipart/form-data; boundary=B", Multipart)]
    [InlineData("application/json", Json)]
    public async Task Both_formats_read_the_same(string contentType, string text)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE"); // decimal comma
        try
        {
            var body = await ReadAsync(text, contentType);
            Assert.Equal(new PebblePayload
            {
                Transcription = "hello \"world\"", RecordedAtMs = 1_700_000_000_000, Client = "ring",
                HasAudio = true, AudioSizeBytes = 3, Latitude = 51.507, Longitude = -0.128,
            }, body.Payload);
            Assert.Equal("51.507,-0.128", body.Payload.Coordinates);
            Assert.Equal("abc.m4a", body.Audio!.FileName);
            using var audio = new MemoryStream();
            await body.Audio.CopyToAsync(audio);
            Assert.Equal(new byte[] { 1, 2, 3 }, audio.ToArray());
            Assert.Contains("Location: https://www.google.com/maps?q=51.507,-0.128\n",
                PayloadConverter.ToTask(body.Payload, new AppConfig()).Notes);
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Theory]
    [InlineData("""{"transcription":"hi"}""")]
    [InlineData("""{"transcription":"hi","latitude":51.5}""")]
    [InlineData("""{"transcription":"hi","latitude":951.5,"longitude":1}""")]
    [InlineData("""{"transcription":"hi","latitude":null,"longitude":"NaN"}""")]
    public async Task A_missing_or_bad_location_is_left_out(string json)
    {
        var payload = (await ReadAsync(json)).Payload;
        Assert.Equal("hi", payload.Transcription);
        Assert.Null(payload.Latitude);
        Assert.Null(payload.Longitude);
        Assert.Null(payload.Coordinates);
        Assert.DoesNotContain("Location", PayloadConverter.ToTask(payload, new AppConfig()).Notes);
    }

    [Fact]
    public void Search_prompt_mentions_the_location_only_when_known()
    {
        Assert.Contains("51.507,-0.128", AiTaskClassifier.SearchPrompt("will it rain?", "51.507,-0.128"));
        Assert.EndsWith("will it rain?", AiTaskClassifier.SearchPrompt("will it rain?", null));
    }

    [Theory]
    [InlineData(51.507, -0.128, "Office")]   // in both, the smaller wins
    [InlineData(51.512, -0.128, "Town")]     // about 560 m north, only in the big one
    [InlineData(51.498, -0.128, "Town")]     // just past its edge, within the phone's rounding
    [InlineData(51.49, -0.128, null)]
    [InlineData(0, 0, null)]
    public void A_location_is_named_after_its_zone(double latitude, double longitude, string? expected) =>
        Assert.Equal(expected, HomeAssistantClient.Zone.NameAt(
            [new("Town", 51.507, -0.128, 950), new("Office", 51.507, -0.128, 100)], latitude, longitude));

    [Theory]
    [InlineData(200, "Home")]
    [InlineData(500, null)]
    public async Task The_timeline_entry_gets_the_zone_name_when_home_assistant_answers(int status, string? expected)
    {
        var dir = Directory.CreateTempSubdirectory("index2sp-zone").FullName;
        using var ha = new HttpListener();
        var haUrl = $"http://127.0.0.1:{FreePort()}";
        ha.Prefixes.Add(haUrl + "/");
        ha.Start();
        try
        {
            var port = FreePort();
            var config = new AppConfig { Port = port, HmacSecret = "key", Timeline = new() { Enabled = true, Password = "correct horse battery" } };
            config.HomeAssistant.Enabled = true;
            config.HomeAssistant.BaseUrl = haUrl;
            config.HomeAssistant.AccessToken = "t";
            var log = new Logger();
            await using var server = new WebhookServer(config, log, null!, null!, null!) { Timeline = new TimelineStore(dir, log) };
            await server.StartAsync();

            var post = PostAsync(port, """{"transcription":"Index webhook test event","latitude":51.507,"longitude":-0.128}""", "d-1");
            Reply(await ha.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10)), status, """
                [{"entity_id":"light.desk","state":"on","attributes":{"friendly_name":"Desk"}},
                 {"entity_id":"zone.quiet","state":"0","attributes":{"latitude":51.507,"longitude":-0.128,"radius":10,"passive":true,"friendly_name":"Quiet"}},
                 {"entity_id":"zone.home","state":"1","attributes":{"latitude":51.5071,"longitude":-0.1279,"radius":100,"passive":false,"friendly_name":"Home"}}]
                """);
            Assert.Equal(HttpStatusCode.OK, (await post).StatusCode);

            var entry = Assert.Single(server.Timeline.Query(null, null, null, null, 9).Entries);
            Assert.Equal(expected, entry.Place);
            Assert.Equal(51.507, entry.Latitude);
            Assert.Equal(expected is null ? 0 : 1, server.Timeline.Query("home", null, null, null, 9).Entries.Count);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("application/json", """{"transcription":"Index webhook test event","test":true,"recordedAt":1,"client":"ring"}""", HttpStatusCode.OK)]
    [InlineData("application/json", """{"event":"button","gesture":"click","clicks":1,"pressedAt":1,"client":"ring"}""", HttpStatusCode.UnprocessableEntity)]
    [InlineData("application/json", "{not json", HttpStatusCode.BadRequest)]
    [InlineData("application/json", "[]", HttpStatusCode.BadRequest)]
    [InlineData("text/plain", "hello", HttpStatusCode.UnsupportedMediaType)]
    public async Task Endpoint_answers_signed_requests_by_content(string contentType, string text, HttpStatusCode expected)
    {
        var port = FreePort();
        await using var server = new WebhookServer(new AppConfig { Port = port, HmacSecret = "key" }, new Logger(), null!, null!, null!);
        await server.StartAsync();
        Assert.Equal(expected, (await PostAsync(port, text, "d-1", contentType)).StatusCode);
    }

    [Fact]
    public async Task A_delivery_runs_once_but_can_be_retried_after_failing()
    {
        var dir = Directory.CreateTempSubdirectory("index2sp-retry").FullName;
        using var sp = new HttpListener();
        var spUrl = $"http://127.0.0.1:{FreePort()}";
        sp.Prefixes.Add(spUrl + "/");
        sp.Start();
        try
        {
            var port = FreePort();
            var config = new AppConfig { Port = port, HmacSecret = "key" };
            config.SuperProductivity.BaseUrl = spUrl;
            var log = new Logger();
            await using var server = new WebhookServer(config, log, new CaptureTagResolver(config.SuperProductivity, log),
                new Outbox(dir, log), new AiTaskClassifier(config.AiClassifier, log));
            await server.StartAsync();
            const string note = """{"transcription":"buy milk","recordedAt":1,"client":"ring"}""";

            // Held open by Super Productivity: a resend meanwhile is told to come back later.
            var first = PostAsync(port, note, "d-1");
            var call = await sp.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(port, note, "d-1")).StatusCode);

            // Rejected outright: a final answer, and the id is free again.
            Reply(call, 401, """{"ok":false,"error":{"message":"bad token"}}""");
            Assert.Equal(HttpStatusCode.FailedDependency, (await first).StatusCode);

            var retry = PostAsync(port, note, "d-1");
            Reply(await sp.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10)), 200, """{"ok":true,"data":{"id":"t1"}}""");
            Assert.Contains("t1", await (await retry).Content.ReadAsStringAsync());

            // Nothing answers for Super Productivity now, so this can only come from the remembered id.
            var repeat = await PostAsync(port, note, "d-1").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
            Assert.Contains("\"duplicate\":true", await repeat.Content.ReadAsStringAsync());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static void Reply(HttpListenerContext call, int status, string json)
    {
        call.Response.StatusCode = status;
        call.Response.ContentType = "application/json";
        call.Response.Close(Encoding.UTF8.GetBytes(json), willBlock: true);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task<HttpResponseMessage> PostAsync(int port, string text, string delivery, string contentType = "application/json")
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var signature = System.Security.Cryptography.HMACSHA256.HashData(
            Encoding.UTF8.GetBytes("key"), Encoding.UTF8.GetBytes($"v1\n{timestamp}\n{delivery}\nsingle-click-hold\n0\n{text}"));
        using var http = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/pebble")
        {
            Content = new StringContent(text, Encoding.UTF8, contentType),
        };
        request.Headers.Add("X-Index-Webhook-Version", "1");
        request.Headers.Add("X-Index-Trigger", "single-click-hold");
        request.Headers.Add("X-Index-Delivery", delivery);
        request.Headers.Add("X-Index-Timestamp", timestamp);
        request.Headers.Add("X-Index-Signature", Convert.ToHexString(signature).ToLowerInvariant());
        return await http.SendAsync(request);
    }
}
