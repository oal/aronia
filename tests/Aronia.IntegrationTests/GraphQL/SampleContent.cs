using System.Net;
using System.Text.Json.Nodes;
using Example.Model;
using Aronia.Testing;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>The sample model's host with a slice of the sample site published (the seed plan's shape, without the hero image).</summary>
internal static class SampleContent
{
    public static readonly Guid Namespace = Guid.Parse("3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6");

    public static Guid Id(string key) => Aronia.Plans.DeterministicId.Create(Namespace, key);

    public static async Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>(), configuration: configuration);
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Namespace}}", "changeset": { "title": "Seed" }, "publish": true,
              "steps": [
                { "create": "author", "key": "kari", "fields": { "name": "Kari Nordmann", "bio": "Writes about content models." } },
                { "create": "tag", "key": "guides", "locale": "en", "fields": { "label": "Guides" } },
                { "create": "tag", "key": "releases", "locale": "en", "fields": { "label": "Releases" } },
                { "create": "landingPage", "key": "home", "site": "main", "locale": "en", "fields": { "slug": "home", "heading": "Home", "summary": "The front page." } },
                { "create": "newsPage", "key": "news", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": { "slug": "news", "heading": "News" } },
                { "create": "siteSettings", "key": "settings", "site": "main", "fields": { "newsPage": { "$key": "news" },
                    "menu": [ { "key": "home", "fields": { "label": "Home", "target": { "kind": "internal", "ref": { "$key": "home" } } } } ] } },
                { "create": "article", "key": "hello-world", "site": "main", "locale": "en", "fields": {
                    "slug": "hello-world", "heading": "Hello world", "summary": "A first article.", "publishedOn": "2027-03-02", "kind": "guide",
                    "author": { "$key": "kari" }, "tags": [ { "$key": "guides" } ],
                    "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Hello." } ] } ] },
                    "sections": [
                      { "type": "hero", "key": "start", "fields": { "headline": "Start here", "callToAction": { "kind": "internal", "ref": { "$key": "home" } } } },
                      { "type": "quote", "key": "editor", "fields": { "text": "Fewer surprises.", "attribution": "An editor" } } ],
                    "seo": { "title": "Hello", "description": null, "noIndex": false } } },
                { "create": "article", "key": "plans-guide", "site": "main", "locale": "en", "fields": {
                    "slug": "a-guide-to-plans", "heading": "A guide to plans", "publishedOn": "2027-02-20", "kind": "guide",
                    "author": { "$key": "kari" }, "tags": [ { "$key": "guides" }, { "$key": "releases" } ] } },
                { "create": "article", "key": "older", "site": "main", "locale": "en", "fields": {
                    "slug": "older", "heading": "An older one", "publishedOn": "2026-11-01", "tags": [ { "$key": "releases" } ] } }
              ]
            }
            """)!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        return host;
    }
}
