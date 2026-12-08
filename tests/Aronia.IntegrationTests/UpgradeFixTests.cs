using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fixes from the upgrade-path and large-content harnesses (scripts/stress/upgrade.sh, scripts/stress/large.sh).
/// </summary>
public sealed class UpgradeFixTests
{
    /// <summary>
    /// A published document projected again without its part being published (another locale's publish, a schema action
    /// such as the contract step of a rename) took the projection's time as its row's publish time: listings sorted
    /// newest first, and <c>where[publishedAt]</c>, then disagreed with the document's own <c>sys.publishedAt</c>, and
    /// every page of a type changed places in "newest first" after a schema apply. The row's time is the document's.
    /// </summary>
    [Fact]
    public async Task A_document_projected_again_keeps_its_publish_time_for_sorting_and_filtering()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await Entries.CreateAndPublishAsync(host, Entries.Article("second", "Second", author, parent: root));
        var en = (await host.Query.GetJson($"entries/{root}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        var publishedAt = (string)en["sys"]!["publishedAt"]!;

        // An hour later only the nb variant publishes: the en document is written again, unchanged in what it says.
        host.Clock.Advance(TimeSpan.FromHours(1));
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = "Heim" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        en = (await host.Query.GetJson($"entries/{root}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(publishedAt, (string)en["sys"]!["publishedAt"]!);
        // Newest first in en: the article published after the root's en document stays ahead of it.
        var newest = (await host.Query.GetJson("entries?site=docs&locale=en&type=article&select=heading")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([second, root], newest["items"]!.AsArray().Select(i => (string)i!["id"]!));
        // A filter on publishedAt agrees with sys.publishedAt.
        var before = Uri.EscapeDataString(DateTimeOffset.Parse(publishedAt, System.Globalization.CultureInfo.InvariantCulture).AddMinutes(1).ToString("O"));
        var filtered = (await host.Query.GetJson($"entries?site=docs&locale=en&type=article&where[publishedAt][lte]={before}&select=heading")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(root, filtered["items"]!.AsArray().Select(i => (string)i!["id"]!));
    }

    /// <summary>
    /// A request body over the server's own limit (Kestrel's MaxRequestBodySize, 30 MB by default: a rich-text document
    /// of that size, say) failed as a 500 (found by the large-content harness): the BadHttpRequestException reading the
    /// body threw was logged as unhandled.
    /// It is <c>usage</c>/<c>tooComplex</c>, like the Query API's own body cap; another malformed body is <c>badInput</c>.
    /// </summary>
    [Fact]
    public async Task A_body_over_the_servers_request_limit_is_a_typed_problem()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), listen: true);
        var (_, root) = await Entries.DocsRootAsync(host);
        // A request declaring a body over Kestrel's default limit (30 000 000 bytes), sent as a raw request that waits for
        // 100-continue: the server answers before any of the body is sent.
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(host.Address!.Host, host.Address.Port, Ct);
        await using var stream = tcp.GetStream();
        var head = $"PATCH /api/authoring/v1/entries/{root} HTTP/1.1\r\nHost: {host.Address.Authority}\r\nAuthorization: Bearer {AroniaTestHost.DevelopmentToken}\r\n" +
            "Content-Type: application/json\r\nContent-Length: 31000000\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head), Ct);
        using var reader = new StreamReader(stream);
        var response = await reader.ReadToEndAsync(Ct);
        Assert.StartsWith("HTTP/1.1 400", response, StringComparison.Ordinal);
        // The body may come chunked: the problem is the JSON object in it.
        var body = JsonNode.Parse(response[response.IndexOf('{', StringComparison.Ordinal)..(response.LastIndexOf('}') + 1)])!;
        Assert.Equal("usage", (string?)body["code"]);
        Assert.Equal("tooComplex", (string?)body["reason"]);
    }

    /// <summary>
    /// A stack's overlay (an entry drafted in two of its layers) is built per request, and its documents took the build's
    /// time as <c>sys.updatedAt</c>: every preview read said the entry changed just now, so a preview sorted by
    /// <c>updatedAt</c> put every overlaid entry first and no two reads agreed. It is when the drafts it reads last changed.
    /// </summary>
    [Fact]
    public async Task An_overlaid_preview_document_is_updated_when_its_drafts_last_changed_not_when_it_is_read()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "a", "b");
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Shared heading" })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["summary"] = "From the changeset" })).Expect(HttpStatusCode.OK);
        var written = host.Clock.GetUtcNow();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, cs);

        host.Clock.Advance(TimeSpan.FromMinutes(10));
        var first = (await host.Query.GetJson("sites/main/resolve?path=/a", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["entry"]!;
        Assert.Equal("Shared heading", (string?)first["fields"]!["heading"]);
        Assert.Equal("From the changeset", (string?)first["fields"]!["summary"]);
        Assert.Equal(written, DateTimeOffset.Parse((string)first["sys"]!["updatedAt"]!, System.Globalization.CultureInfo.InvariantCulture));
        host.Clock.Advance(TimeSpan.FromMinutes(10));
        var second = (await host.Query.GetJson("sites/main/resolve?path=/a", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["entry"]!;
        Assert.Equal((string?)first["sys"]!["updatedAt"], (string?)second["sys"]!["updatedAt"]);
        // Sorted by updatedAt, the page drafted most recently comes first, and the overlaid one keeps its place.
        (await Cs.PatchAsync(host, pages[1], null, new JsonObject { ["heading"] = "Later" })).Expect(HttpStatusCode.OK);
        var listed = (await host.Query.GetJson($"entries?site=main&type=landingPage&where[parent]={root}&sort=-updatedAt&select=heading", PreviewTests.With(token)))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal([pages[1], pages[0]], listed["items"]!.AsArray().Select(i => (string)i!["id"]!));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
