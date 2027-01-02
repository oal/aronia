using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;

namespace Aronia.Cli.Tests;

/// <summary>A host's answers are read from their bytes, and as the text they are when those aren't plain UTF-8.</summary>
public sealed class HostClientTests
{
    private sealed class Answer(HttpStatusCode status, byte[] body, string? contentType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = contentType is null ? null : MediaTypeHeaderValue.Parse(contentType);
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }

    private static async Task<JsonNode?> ReadAsync(byte[] body, string? contentType = "application/json; charset=utf-8", HttpStatusCode status = HttpStatusCode.OK)
    {
        var context = new CliContext
        {
            Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Path.GetTempPath(),
            GetEnvironmentVariable = _ => null, CreateHttpHandler = () => new Answer(status, body, contentType),
        };
        using var client = new HostClient(context, new Uri("http://cms.example.com"), token: null, client: "test", agent: false);
        return (await client.SendAsync(HttpMethod.Get, "api/authoring/v1/meta", null, null, TestContext.Current.CancellationToken)).Json;
    }

    private const string Json = """{"name":"Blåbær 😀"}""";

    public static TheoryData<byte[], string?> Encoded() => new()
    {
        { Encoding.UTF8.GetBytes(Json), "application/json; charset=utf-8" },
        { Encoding.UTF8.GetBytes(Json), "application/problem+json; charset=\"UTF-8\"" },
        { Encoding.UTF8.GetBytes(Json), "application/json" },
        { Encoding.UTF8.GetBytes(Json), null },
        { [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(Json)], "application/json" },
        { Encoding.Unicode.GetBytes(Json), "application/json; charset=utf-16" },
    };

    [Theory]
    [MemberData(nameof(Encoded))]
    public async Task Reads_json_in_the_encoding_it_comes_in(byte[] body, string? contentType) =>
        Assert.Equal("Blåbær 😀", (string?)(await ReadAsync(body, contentType))?["name"]);

    [Fact]
    public async Task Bytes_that_arent_utf8_read_as_replacement_characters() =>
        Assert.Equal("a\ufffdb", (string?)(await ReadAsync([.. "{\"name\":\"a"u8, 0xE5, .. "b\"}"u8]))?["name"]);

    [Fact]
    public async Task An_empty_answer_has_no_json() => Assert.Null(await ReadAsync([]));

    [Fact]
    public async Task An_answer_that_isnt_json_and_a_refusal_are_problems()
    {
        var bad = (await Assert.ThrowsAsync<CliProblemException>(() => ReadAsync("<html>"u8.ToArray(), "text/html"))).Problem;
        Assert.Equal(("internal", "badResponse"), (bad.Code, bad.Reason));
        var refused = (await Assert.ThrowsAsync<CliProblemException>(() =>
            ReadAsync("""{"code":"refused","reason":"scope","detail":"Nei, blåbær."}"""u8.ToArray(), "application/problem+json", HttpStatusCode.Forbidden))).Problem;
        Assert.Equal(("refused", "scope", "Nei, blåbær."), (refused.Code, refused.Reason, refused.Message));
    }
}
