using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Index2SP.Tests;

public class OllamaClientTests
{
    [Theory]
    [InlineData("192.168.1.5:11434", "http://192.168.1.5:11434")]
    [InlineData("localhost:11434/", "http://localhost:11434")]
    [InlineData(" https://ollama.example/ ", "https://ollama.example")]
    [InlineData("", "http://127.0.0.1:11434")]
    [InlineData(null, "http://127.0.0.1:11434")]
    public void Normalizes_the_server_url(string? url, string expected) =>
        Assert.Equal(expected, OllamaClient.NormalizeUrl(url));

    [Fact]
    public async Task Lists_models_from_a_url_without_a_scheme()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        _ = Task.Run(async () =>
        {
            var ctx = await server.GetContextAsync();
            ctx.Response.StatusCode = ctx.Request.Url!.AbsolutePath == "/api/tags" ? 200 : 404;
            ctx.Response.Close(Encoding.UTF8.GetBytes("""{"models":[{"name":"qwen3:8b"},{"model":"gpt-oss:20b"}]}"""), willBlock: false);
        });

        using var client = new OllamaClient($"127.0.0.1:{port}", 5);
        Assert.Equal(new[] { "qwen3:8b", "gpt-oss:20b" }, (await client.GetModelsAsync()).Select(m => m.Id));
    }
}
