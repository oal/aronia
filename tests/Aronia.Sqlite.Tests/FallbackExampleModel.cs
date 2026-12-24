using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// The sample model with the main site in canonical fallback mode, so its English-only pages have fallback routes in
/// Norwegian as well.
/// </summary>
internal sealed class FallbackExampleModel : IContentModel
{
    private static readonly Lazy<ContentModel> Built = new(() =>
    {
        var manifest = JsonNode.Parse(Example.Model.ExampleModel.Model.ManifestJson)!.AsObject();
        manifest["sites"]!.AsArray().Single(s => (string?)s!["id"] == "main")!["fallbackRouting"] = "canonical";
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
        manifest["hash"] = hash;
        var sites = Example.Model.ExampleModel.Model.Sites.Select(s => s.Id == "main" ? s with { FallbackRouting = FallbackRouting.Canonical } : s).ToList();
        return new ContentModel(manifest.ToJsonString(), hash, Example.Model.ExampleModel.Model.Types, sites);
    });

    public static ContentModel Model => Built.Value;
}

/// <summary>The main site with its canonical fallback mode.</summary>
internal sealed class CanonicalMainSite : ISite
{
    public static SiteDefinition Definition => FallbackExampleModel.Model.Sites.Single(s => s.Id == "main");
}
