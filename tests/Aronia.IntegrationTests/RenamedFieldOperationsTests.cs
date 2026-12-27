using System.Net;
using System.Text.Json.Nodes;
using Aronia.IntegrationTests.Reading;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>An operation takes a renamed field's earlier key (<c>RenamedFrom</c>) as the field it is, as <c>entries.update</c> does.</summary>
public sealed class RenamedFieldOperationsTests
{
    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>());

    [Fact]
    public async Task AddLocale_refuses_an_invariant_field_named_by_its_earlier_key_as_it_does_by_its_current_key()
    {
        await using var host = await StartAsync();
        var author = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "person",
            ["fields"] = new JsonObject { ["name"] = "Kari" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var essay = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "essay",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["author"] = author },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        var current = (await host.Authoring.PostJson($"entries/{essay}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["publishedOn"] = "2027-04-01" },
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/fields/publishedOn", (string?)current["errors"]![0]!["pointer"]);
        Assert.Equal("Not a localized field", (string?)current["errors"]![0]!["message"]);

        var earlier = (await host.Authoring.PostJson($"entries/{essay}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["date"] = "2027-04-01" },
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/fields/date", (string?)earlier["errors"]![0]!["pointer"]);
        Assert.Equal("Not a localized field", (string?)earlier["errors"]![0]!["message"]);
    }

    [Fact]
    public async Task AddLocale_stores_a_localized_field_named_by_its_earlier_key()
    {
        await using var host = await StartAsync();
        var entry = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "sorted",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["heading"] = "Hei" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        var added = (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["blurb"] = "Dekk" },
        })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("Dekk", (string?)added["entry"]!["fields"]!["deck"]);
    }
}
