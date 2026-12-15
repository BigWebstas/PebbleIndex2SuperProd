using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Index2SP.Tests;

public class YellTests
{
    [Theory]
    [InlineData("yell dinner is ready", "dinner is ready")]
    [InlineData("Yell, dinner is ready!", "dinner is ready!")]
    [InlineData("  YELL: come upstairs", "come upstairs")]
    public void Utterances_starting_with_yell_are_yelled(string text, string expected) =>
        Assert.Equal(expected, WebhookServer.YellText(text));

    [Theory]
    [InlineData("yellow paint for the shed")]
    [InlineData("yelling lessons")]
    [InlineData("don't yell at the dog")]
    [InlineData("yell")]
    [InlineData("Yell.")]
    [InlineData("")]
    [InlineData(null)]
    public void Everything_else_is_not(string? text) =>
        Assert.Null(WebhookServer.YellText(text));

    [Fact]
    public async Task Runs_the_script_with_intro_and_words()
    {
        using var ha = new FakeHa(muted: "off");
        using var client = new HomeAssistantClient(ha.Config);

        Assert.True(await client.YellAsync("dinner is ready"));

        var body = JsonDocument.Parse(Assert.Single(ha.Posts)).RootElement;
        Assert.Equal("script.say_greeting", body.GetProperty("entity_id").GetString());
        Assert.Equal("Jarvis here: dinner is ready", body.GetProperty("variables").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Says_nothing_while_muted()
    {
        using var ha = new FakeHa(muted: "on");
        using var client = new HomeAssistantClient(ha.Config);

        Assert.False(await client.YellAsync("dinner is ready"));
        Assert.Empty(ha.Posts);
    }

    [Fact]
    public async Task Missing_script_is_an_error()
    {
        using var ha = new FakeHa(muted: "off");
        ha.Config.YellScript = "script.nope";
        using var client = new HomeAssistantClient(ha.Config);

        await Assert.ThrowsAsync<HomeAssistantApiException>(() => client.YellAsync("hi"));
        Assert.Empty(ha.Posts);
    }

    private sealed class FakeHa : IDisposable
    {
        private readonly HttpListener _listener = new();
        public List<string> Posts { get; } = new();
        public AppConfig.HomeAssistantConfig Config { get; }

        public FakeHa(string muted)
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
            probe.Stop();

            Config = new AppConfig.HomeAssistantConfig
            {
                BaseUrl = url, AccessToken = "t", YellScript = "script.say_greeting",
                YellIntro = "Jarvis here:", YellDisabledBy = "input_boolean.mute",
            };
            _listener.Prefixes.Add(url + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch (Exception) { return; }

                    var (status, reply) = (ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath) switch
                    {
                        ("GET", "/api/states/input_boolean.mute") => (200, $$"""{"state":"{{muted}}"}"""),
                        ("GET", "/api/states/script.say_greeting") => (200, """{"state":"off"}"""),
                        ("POST", "/api/services/script/turn_on") => (200, "[]"),
                        _ => (404, "{}"),
                    };
                    if (ctx.Request.HttpMethod == "POST")
                        Posts.Add(await new StreamReader(ctx.Request.InputStream).ReadToEndAsync());
                    ctx.Response.StatusCode = status;
                    ctx.Response.Close(Encoding.UTF8.GetBytes(reply), willBlock: false);
                }
            });
        }

        public void Dispose() => _listener.Close();
    }
}
