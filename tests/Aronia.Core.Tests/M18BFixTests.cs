using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Webhooks;

namespace Aronia.Core.Tests;

/// <summary>The fixes from M18-B's verification that need a model the test model doesn't have: a filterable field gated on one type of two, a gated title and slug.</summary>
public sealed class M18BFixTests
{
    private const string Manifest = """
        {
          "formatVersion": 1,
          "hash": "sha256:gates",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            {
              "key": "open", "name": "Open", "kind": "page", "localized": false, "titleField": "name",
              "route": { "tokens": ["parent", "slug"], "tree": true },
              "fields": [
                { "key": "slug", "kind": "slug", "required": true, "builtIn": true },
                { "key": "name", "kind": "text", "required": true },
                { "key": "rank", "kind": "number", "format": "int32", "filterable": true }
              ]
            },
            {
              "key": "closed", "name": "Closed", "kind": "page", "localized": false, "titleField": "name",
              "route": { "tokens": ["parent", "slug"], "tree": true },
              "fields": [
                { "key": "slug", "kind": "slug", "required": true, "builtIn": true, "requiresPermission": "secret" },
                { "key": "name", "kind": "text", "required": true, "requiresPermission": "secret" },
                { "key": "rank", "kind": "number", "format": "int32", "filterable": true, "requiresPermission": "secret" }
              ]
            }
          ]
        }
        """;

    private static readonly ContentSchema Schema = ContentSchema.Parse(Manifest);

    private static readonly Actor Reader = new(ActorKind.Service, "reader", "Reader", null, ["*"]) { Permissions = ["content.read"] };

    private static readonly Actor Holder = new(ActorKind.Service, "holder", "Holder", null, ["*"]) { Permissions = ["content.read", "secret"] };

    /// <summary>Fix 4: a where on several types is checked against the field of every type, not the first one's.</summary>
    [Fact]
    public void A_where_field_gated_on_any_of_the_webhooks_types_is_gated()
    {
        var types = new[] { Schema.FindType("open")!, Schema.FindType("closed")! };
        var where = QueryParser.ParseWhere(new JsonObject { ["rank"] = new JsonObject { ["gt"] = 3 } }, types);
        Assert.Equal("rank", WebhookDocuments.GatedIn(where, Reader, types));
        Assert.Null(WebhookDocuments.GatedIn(where, Holder, types));
        Assert.Null(WebhookDocuments.GatedIn(where, Reader, [Schema.FindType("open")!]));
    }

    /// <summary>Fix 6: sys values derived from a gated field (the title, the URL from the slug) are nulled, in references too.</summary>
    [Fact]
    public void Sys_values_derived_from_a_gated_field_are_nulled_in_the_document_and_its_references()
    {
        var gate = WebhookDocuments.GatedFields(Schema, Reader);
        var body = new JsonObject
        {
            ["id"] = "1", ["type"] = "closed",
            ["sys"] = new JsonObject { ["title"] = "Secret", ["url"] = "/secret", ["alternates"] = new JsonObject { ["nb"] = "/hemmelig" } },
            ["fields"] = new JsonObject
            {
                ["name"] = "Secret", ["rank"] = 1,
                ["link"] = new JsonObject { ["id"] = "2", ["type"] = "closed", ["sys"] = new JsonObject { ["title"] = "Other", ["url"] = "/other" } },
                ["expanded"] = new JsonObject { ["id"] = "3", ["type"] = "closed", ["sys"] = new JsonObject { ["title"] = "Third" }, ["fields"] = new JsonObject { ["rank"] = 2 } },
                ["open"] = new JsonObject { ["id"] = "4", ["type"] = "open", ["sys"] = new JsonObject { ["title"] = "Shown", ["url"] = "/shown" } },
            },
        };
        WebhookDocuments.Strip(body, gate);
        Assert.Null(body["sys"]!["title"]);
        Assert.Null(body["sys"]!["url"]);
        Assert.Empty(body["sys"]!["alternates"]!.AsObject());
        var fields = body["fields"]!.AsObject();
        Assert.False(fields.ContainsKey("name"));
        Assert.False(fields.ContainsKey("rank"));
        Assert.Null(fields["link"]!["sys"]!["title"]);
        Assert.Null(fields["link"]!["sys"]!["url"]);
        Assert.Null(fields["expanded"]!["sys"]!["title"]);
        Assert.False(fields["expanded"]!["fields"]!.AsObject().ContainsKey("rank"));
        Assert.Equal("Shown", (string?)fields["open"]!["sys"]!["title"]);
        Assert.Equal("/shown", (string?)fields["open"]!["sys"]!["url"]);
    }
}
