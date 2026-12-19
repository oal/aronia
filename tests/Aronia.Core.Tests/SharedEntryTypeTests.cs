using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// Which types' entries may belong to no site (<see cref="ContentTypeSchema.MayBelongToNoSite"/>): the rule
/// <c>entries.create</c> applies and <c>access.mine</c>'s <c>unsited</c> lists.
/// </summary>
public sealed class SharedEntryTypeTests
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1,
          "hash": "sha256:shared",
          "sites": [
            { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" },
            { "id": "docs", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" }
          ],
          "types": [
            { "key": "author", "name": "Author", "kind": "entry", "localized": false, "fields": [ { "key": "name", "kind": "text" } ] },
            { "key": "image", "name": "Image", "kind": "asset", "localized": false, "fields": [] },
            { "key": "guide", "name": "Guide", "kind": "entry", "localized": false, "allowedSites": ["docs"], "fields": [ { "key": "name", "kind": "text" } ] },
            { "key": "settings", "name": "Settings", "kind": "entry", "localized": false, "singleton": true, "fields": [ { "key": "name", "kind": "text" } ] },
            { "key": "redirect", "name": "Redirect", "kind": "entry", "localized": false, "redirects": true, "fields": [ { "key": "from", "kind": "text" } ] }
          ]
        }
        """);

    [Theory]
    [InlineData("author", true)]
    [InlineData("image", true)]
    [InlineData("guide", false)]
    [InlineData("settings", false)]
    [InlineData("redirect", false)]
    public void Only_types_neither_site_scoped_nor_limited_to_sites_may_belong_to_no_site(string type, bool shared)
    {
        Assert.Equal(shared, Schema.FindType(type)!.MayBelongToNoSite);
    }

    [Fact]
    public void A_type_limited_to_sites_is_allowed_only_in_them()
    {
        Assert.True(Schema.FindType("guide")!.AllowedIn("docs"));
        Assert.False(Schema.FindType("guide")!.AllowedIn("main"));
        Assert.True(Schema.FindType("author")!.AllowedIn("main"));
    }
}
