using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.Razor.Tests;

/// <summary>
/// Where a site the host renders is previewed (docs/adr/0029-site-host-names-in-configuration.md): at its origin with the
/// standard route, else on the CMS's address (the configured one, or wherever the CMS is opened).
/// </summary>
public sealed class PreviewAddressTests
{
    private static async Task<JsonArray> SitesAsync(AroniaTestHost host)
    {
        using var response = await host.Authoring.GetAsync(new Uri("sites", UriKind.Relative), TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!["items"]!.AsArray();
    }

    private static JsonNode Site(JsonArray sites, string id) => sites.Single(s => (string?)s!["id"] == id)!;

    [Fact]
    public async Task A_rendered_site_previews_at_its_origin_else_on_the_cms_address()
    {
        await using (var host = await SiteHost.StartAsync())
        {
            var sites = await SitesAsync(host);
            Assert.Equal("https://www.example.com/__aronia/preview?path=/#token={token}", (string?)Site(sites, "main")["preview"]);
            // A host per locale: each locale at its own origin (the site's is the default locale's).
            Assert.Equal("https://example.no/__aronia/preview?path=/#token={token}", (string?)Site(sites, "hosts")["previews"]!["nb"]);
            Assert.Equal("https://example.com/__aronia/preview?path=/#token={token}", (string?)Site(sites, "hosts")["preview"]);
        }
        await using (var host = await SiteHost.StartAsync(configuration: new()))
        {
            var sites = await SitesAsync(host);
            // No origin: the site this host renders answers on the CMS's address, wherever it is opened; the other site has no preview.
            Assert.Equal("/__aronia/preview?path=/#token={token}", (string?)Site(sites, "main")["preview"]);
            Assert.Null(Site(sites, "hosts")["preview"]);
            var created = await host.SendAsync("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true });
            Assert.StartsWith("/__aronia/preview?path=/#token=arp_", (string?)created.Json["url"], StringComparison.Ordinal);
        }
        await using (var host = await SiteHost.StartAsync(configuration: new() { ["Aronia:Admin:Origin"] = "https://cms.example.org" }))
        {
            Assert.Equal("https://cms.example.org/__aronia/preview?path=/#token={token}", (string?)Site(await SitesAsync(host), "main")["preview"]);
        }
    }
}
