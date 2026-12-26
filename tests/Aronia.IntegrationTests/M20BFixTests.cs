using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// The fixes from M20-B's verification, made in M20-D (docs/spec/09-security.md, "Verification fixes (M20-D)"): each
/// test failed before its fix, unless it says it is a check that held.
/// </summary>
public sealed class M20BFixTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_blobs, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> HookRole = new()
    {
        ["Aronia:Access:Roles:hooks:0"] = "content.read",
        ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage",
    };

    private static Action<HttpRequestMessage> As(string token, string? visitor = null) => r =>
    {
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (visitor is not null)
        {
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", visitor);
        }
    };

    private static async Task<List<JsonObject>> DeliveriesAsync(AroniaTestHost host, string webhook, Func<List<JsonObject>, bool> done)
    {
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await dispatcher.RunAsync(Ct);
            var items = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .Select(d => (JsonObject)d!).Reverse().ToList();
            if (done(items))
            {
                return items;
            }
            Assert.True(DateTime.UtcNow < deadline, "the deliveries are dispatched");
            await Task.Delay(100, Ct);
        }
    }

    private static JsonObject Data(JsonObject delivery) => (JsonObject)delivery["payload"]!["data"]!;

    /// <summary>
    /// A <c>visibility: public</c> webhook delivers what the public may read, and the public reads no draft: a webhook
    /// subscribed to draft events (<c>entry.created</c>, <c>entry.draftSaved</c>) carried the draft's unpublished text of
    /// a public page. Draft documents are withheld from it now, as a restricted entry's are.
    /// </summary>
    [Fact]
    public async Task A_public_webhook_never_carries_a_draft()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: HookRole);
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var hook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "public index", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.created", "entry.draftSaved", "entry.published"),
            ["types"] = new JsonArray("article"), ["include"] = "document", ["visibility"] = "public",
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;

        var article = await Entries.CreateAsync(host, Entries.Article("unreleased", "Unreleased plans", author, parent: root,
            extra: new JsonObject { ["summary"] = "Draft zebradraftsecret" }));
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Next zebranextsecret" } })).Expect(HttpStatusCode.OK);

        static string Type(JsonObject d) => (string)d["payload"]!["type"]!;
        var items = await DeliveriesAsync(host, hook, list => list.Count(d => Type(d) == "entry.published") == 1 && list.Count(d => Type(d) == "entry.draftSaved") >= 2);
        var drafts = items.Where(d => Type(d) is "entry.created" or "entry.draftSaved").Select(Data).ToList();
        Assert.Contains(items, d => Type(d) == "entry.created");
        Assert.All(drafts, d => Assert.Equal(WebhookDocuments.Withheld, (string?)d["documentReason"]));
        Assert.All(drafts, d => Assert.Null(d["document"]));
        var published = Data(items.Single(d => Type(d) == "entry.published"));
        Assert.Equal("Draft zebradraftsecret", (string?)published["document"]!["body"]!["fields"]!["summary"]);
        Assert.DoesNotContain("zebranextsecret", string.Join("\n", items.Select(i => i.ToJsonString())), StringComparison.Ordinal);
    }

    /// <summary>
    /// A check that held (no fix): a restricted asset in a field with a visibility. The field is left out before
    /// references are loaded, so a reader it doesn't admit gets neither the stub nor a URL; a member who sees both gets a
    /// signed URL in a private answer; a member who isn't admitted to the asset gets the field as null.
    /// </summary>
    [Fact]
    public async Task A_restricted_file_in_a_members_only_field_reaches_only_readers_admitted_to_both()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());
        var (author, root) = await Entries.DocsRootAsync(host);
        var sha = (string)(await MediaTests.UploadAsync(host, Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n"), "Minutes.pdf", "application/pdf"))
            .Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var file = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "file", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["title"] = "Minutes" },
        });
        (await host.Authoring.PostJson($"entries/{file}/visibility", new JsonObject { ["visibility"] = new JsonArray("staff") })).Expect(HttpStatusCode.OK);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("minutes", "Minutes", author, parent: root, extra: new JsonObject { ["memberFile"] = file }));
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = "docs", ["groups"] = new JsonArray("members", "staff"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;

        foreach (var reader in new Action<HttpRequestMessage>?[] { null, As(token, "public"), As(token, "staff") })
        {
            var read = (await host.Query.GetJson($"entries/{article}?site=docs", reader)).Expect(HttpStatusCode.OK);
            Assert.False(read.Json["fields"]!.AsObject().ContainsKey("memberFile"));
            Assert.DoesNotContain(file, read.Json.ToJsonString(), StringComparison.Ordinal);
        }
        var member = (await host.Query.GetJson($"entries/{article}?site=docs", As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.True(member.Json["fields"]!.AsObject().ContainsKey("memberFile"));
        Assert.Null(member.Json["fields"]!["memberFile"]);
        Assert.True(member.Response.Headers.CacheControl!.Private);
        var both = (await host.Query.GetJson($"entries/{article}?site=docs", As(token, "members,staff"))).Expect(HttpStatusCode.OK);
        Assert.True(both.Response.Headers.CacheControl!.Private);
        var url = (string)both.Json["fields"]!["memberFile"]!["url"]!;
        Assert.Contains("&access=", url, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await host.Query.GetAsync(new Uri(url, UriKind.RelativeOrAbsolute), Ct)).StatusCode);
    }
}
