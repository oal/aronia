using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Example.Model;
using Aronia.Testing;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>The sample model's host with a slice of the sample site published (the seed plan's shape, with its own dates, without the lead images).</summary>
internal static class SampleContent
{
    public static readonly Guid Namespace = Guid.Parse("3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6");

    public static Guid Id(string key) => Aronia.Plans.DeterministicId.Create(Namespace, key);

    public static async Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var blobs = Directory.CreateTempSubdirectory("aronia-graphql-blobs-").FullName;
        AroniaTestHost host;
        try
        {
            host = await AroniaTestHost.StartAsync<ExampleModel>(cms =>
            {
                cms.AddSite<MainSite>().UseFileSystemBlobs(blobs);
                cms.Services.AddSingleton(_ => new TemporaryDirectory(blobs));
            }, configuration: configuration);
            // Resolve it now: the DI container disposes factory-created singletons when the host stops, not registered instances.
            _ = host.Services.GetRequiredService<TemporaryDirectory>();
        }
        catch
        {
            Delete(blobs);
            throw;
        }
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Namespace}}", "changeset": { "title": "Seed" }, "publish": true,
              "steps": [
                { "create": "author", "key": "ingrid", "fields": { "name": "Ingrid Haugland", "bio": "Designs our shells and insulation layers." } },
                { "create": "tag", "key": "hiking", "locale": "en", "fields": { "label": "Hiking" } },
                { "create": "tag", "key": "camping", "locale": "en", "fields": { "label": "Camping" } },
                { "create": "landingPage", "key": "home", "site": "main", "locale": "en", "fields": { "slug": "home", "heading": "Halvard Outdoor", "summary": "Gear for long days in the mountains." } },
                { "create": "newsPage", "key": "journal", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": { "slug": "journal", "heading": "Journal" } },
                { "create": "siteSettings", "key": "settings", "site": "main", "fields": { "newsPage": { "$key": "journal" } } },
                { "create": "menu", "key": "main-menu", "site": "main", "locale": "en", "fields": { "key": "main",
                    "items": [ { "type": "menuItem", "key": "journal", "fields": { "label": "Journal", "link": { "kind": "internal", "ref": { "$key": "journal" } } } } ] } },
                { "create": "article", "key": "autumn-layering", "site": "main", "locale": "en", "fields": {
                    "slug": "layering-for-autumn-hikes", "heading": "Layering for autumn hikes", "summary": "Three layers for a mountain day.", "publishedOn": "2027-03-02", "kind": "guide",
                    "author": { "$key": "ingrid" }, "tags": [ { "$key": "hiking" } ],
                    "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Dress in layers." } ] } ] },
                    "sections": [
                      { "type": "hero", "key": "start", "fields": { "headline": "Built in layers", "callToAction": { "kind": "internal", "ref": { "$key": "home" } } } },
                      { "type": "quote", "key": "tester", "fields": { "text": "Dry all day.", "attribution": "A tester" } } ],
                    "factBox": { "type": "factBox", "key": "facts", "fields": { "title": "At a glance", "facts": [ { "key": "base", "fields": { "text": "A base layer" } } ] } },
                    "seo": { "title": "Layering", "description": null, "noIndex": false } } },
                { "create": "article", "key": "ridge-run", "site": "main", "locale": "en", "fields": {
                    "slug": "a-long-day-on-the-ridge", "heading": "A long day on the ridge", "publishedOn": "2027-02-20", "kind": "guide",
                    "author": { "$key": "ingrid" }, "tags": [ { "$key": "hiking" }, { "$key": "camping" } ] } },
                { "create": "article", "key": "older", "site": "main", "locale": "en", "fields": {
                    "slug": "older", "heading": "Notes from the archive", "publishedOn": "2026-11-01", "tags": [ { "$key": "camping" } ] } }
              ]
            }
            """)!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        return host;
    }

    private static void Delete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class TemporaryDirectory(string path) : IDisposable
    {
        public void Dispose() => Delete(path);
    }
}
