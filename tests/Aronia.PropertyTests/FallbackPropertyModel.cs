using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia;
using Aronia.TestModel;

namespace Aronia.PropertyTests;

/// <summary>
/// The test model with two more sites for the fallback-route property programs: a three-locale chain (nn -> nb -> en)
/// in canonical mode, and a two-locale site in redirect mode.
/// </summary>
internal sealed class FallbackPropertyModel : IContentModel
{
    public static ContentModel Model { get; } = Build();

    private static ContentModel Build()
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        manifest["sites"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "fallbackchain",
            ["locales"] = new JsonArray("en", "nb", "nn"),
            ["defaultLocale"] = "en",
            ["urlStrategy"] = "hostPerLocale",
            ["fallbacks"] = new JsonObject
            {
                ["en"] = new JsonArray(),
                ["nb"] = new JsonArray("en"),
                ["nn"] = new JsonArray("nb", "en"),
            },
            ["fallbackRouting"] = "canonical",
        });
        manifest["sites"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "fallbackredirect",
            ["locales"] = new JsonArray("en", "nb"),
            ["defaultLocale"] = "en",
            ["urlStrategy"] = "hostPerLocale",
            ["fallbackRouting"] = "redirect",
        });
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
        manifest["hash"] = hash;
        return new ContentModel(manifest.ToJsonString(), hash, TestModel.TestModel.Model.Types,
            [.. TestModel.TestModel.Model.Sites, FallbackChainSite.Definition, FallbackRedirectSite.Definition]);
    }
}

/// <summary>A three-locale site whose fallback chain is nn -> [nb, en] and nb -> [en], serving fallback content canonically.</summary>
public sealed class FallbackChainSite : ISite
{
    public static SiteDefinition Definition { get; } = new("fallbackchain", ["en", "nb", "nn"], UrlStrategy.HostPerLocale,
        new Dictionary<string, IReadOnlyList<string>>
        {
            ["en"] = [],
            ["nb"] = ["en"],
            ["nn"] = ["nb", "en"],
        })
    {
        FallbackRouting = FallbackRouting.Canonical,
    };
}

/// <summary>A two-locale site in redirect fallback mode, each locale on its own host.</summary>
public sealed class FallbackRedirectSite : ISite
{
    public static SiteDefinition Definition { get; } = new("fallbackredirect", ["en", "nb"], UrlStrategy.HostPerLocale)
    {
        FallbackRouting = FallbackRouting.Redirect,
    };
}

/// <summary>
/// The test model with another site in canonical fallback mode where a localized story hangs below a category's
/// reference prefix (<c>s/{category.slug}/{slug}</c>), for the prefix-and-hidden-story property program.
/// </summary>
internal sealed class PrefixFallbackPropertyModel : IContentModel
{
    public static ContentModel Model { get; } = Build();

    private static ContentModel Build()
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        var story = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "story")!.AsObject();
        var product = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "product")!.AsObject();
        var category = product["fields"]!.AsArray().Single(f => (string?)f!["key"] == "category")!.DeepClone();
        category["required"] = false;
        category["nullable"] = true;
        story["fields"]!.AsArray().Add(category);
        story["route"] = new JsonObject
        {
            ["tokens"] = new JsonArray("literal:s", "ref:category:slug", "slug"),
            ["tree"] = false,
        };
        manifest["sites"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "prefixfallback",
            ["locales"] = new JsonArray("en", "nb"),
            ["defaultLocale"] = "en",
            ["urlStrategy"] = "hostPerLocale",
            ["fallbackRouting"] = "canonical",
        });
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
        manifest["hash"] = hash;
        return new ContentModel(manifest.ToJsonString(), hash, TestModel.TestModel.Model.Types,
            [.. TestModel.TestModel.Model.Sites, PrefixFallbackSite.Definition]);
    }
}

/// <summary>A two-locale site in canonical fallback mode whose stories hang below a category reference prefix.</summary>
public sealed class PrefixFallbackSite : ISite
{
    public static SiteDefinition Definition { get; } = new("prefixfallback", ["en", "nb"], UrlStrategy.HostPerLocale)
    {
        FallbackRouting = FallbackRouting.Canonical,
    };
}
