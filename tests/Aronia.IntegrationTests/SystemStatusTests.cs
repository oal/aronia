using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>system.status</c> lists only what the actor may read (docs/spec/09-security.md#grant-limits-m21): reserved pages, shared
/// host names and stored redirects are limited to the sites the actor's grants reach, before the count limit applies.
/// </summary>
public sealed class SystemStatusTests
{
    private const string Reader = "reader@example.com";
    private const string CanonicalReader = "canonical-reader@example.com";

    private static readonly Dictionary<string, string?> Apart = new()
    {
        ["Aronia:Sites:main:Origin"] = "https://www.example.com",
        ["Aronia:Sites:canonical:Origin"] = "https://docs.example.com",
        ["Aronia:Admin:Origin"] = "https://cms.example.com",
        [$"Aronia:Access:Grants:{Reader}:Roles:0"] = "viewer",
        [$"Aronia:Access:Grants:{Reader}:Site"] = "main",
        [$"Aronia:Access:Grants:{CanonicalReader}:Roles:0"] = "viewer",
        [$"Aronia:Access:Grants:{CanonicalReader}:Site"] = "canonical",
    };

    [Fact]
    public async Task Status_lists_reserved_pages_and_stored_redirects_only_for_sites_the_actor_may_read()
    {
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.CanonicalSite>().AddIdentity(), configuration: Apart);
        try
        {
            var mainRoot = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
            var mainAdmin = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("admin", parent: mainRoot, site: "main"));
            var canonicalRoot = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "canonical"));
            var canonicalAdmin = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("admin", parent: canonicalRoot, site: "canonical"));
            JsonObject Redirect(string site, string from) => new()
            {
                ["type"] = "redirect", ["site"] = site,
                ["fields"] = new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.org/" } },
            };
            var mainRedirect = await Entries.CreateAndPublishAsync(host, Redirect("main", "/old-main"));
            var canonicalRedirect = await Entries.CreateAndPublishAsync(host, Redirect("canonical", "/old-canonical"));
            // Published before the rule refused queries: stored with one now.
            foreach (var (entry, from) in new[] { (mainRedirect, "/old-main?x=1"), (canonicalRedirect, "/old-canonical#top") })
            {
                await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = jsonb_set(data, '{from}', to_jsonb($1::text)) WHERE entry_id = $2::uuid", from, entry);
                await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,from}', to_jsonb($1::text)) WHERE entry_id = $2::uuid", from, entry);
            }

            // Both sites share a host name with the CMS now: main with the admin, canonical with the issuer.
            host = await host.RestartAsync(new Dictionary<string, string?>
            {
                ["Aronia:Admin:Origin"] = "https://www.example.com",
                ["Aronia:Identity:Issuer"] = "https://docs.example.com",
            });
            var all = (await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(2, all["addresses"]!["reserved"]!.AsArray().Count);
            Assert.Equal(2, all["addresses"]!["shared"]!.AsArray().Select(s => (string?)s!["site"]).Distinct().Count());
            Assert.Equal(2, all["redirects"]!.AsArray().Count);

            using var reader = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Reader, "Reader", ["admin"], TestContext.Current.CancellationToken));
            var mine = (await reader.GetJson("status")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal([$"{mainAdmin} /admin /admin"], mine["addresses"]!["reserved"]!.AsArray().Select(p => $"{p!["entry"]} {p["path"]} {p["address"]}"));
            Assert.Equal(["main www.example.com"], mine["addresses"]!["shared"]!.AsArray().Select(s => $"{s!["site"]} {s["hostName"]}"));
            Assert.Equal([$"{mainRedirect} main /old-main?x=1"], mine["redirects"]!.AsArray().Select(r => $"{r!["entry"]} {r["site"]} {r["from"]}"));

            using var canonicalReader = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(CanonicalReader, "Canonical reader", ["admin"], TestContext.Current.CancellationToken));
            var theirs = (await canonicalReader.GetJson("status")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal([$"{canonicalAdmin} /admin /admin"], theirs["addresses"]!["reserved"]!.AsArray().Select(p => $"{p!["entry"]} {p["path"]} {p["address"]}"));
            Assert.Equal(["canonical docs.example.com"], theirs["addresses"]!["shared"]!.AsArray().Select(s => $"{s!["site"]} {s["hostName"]}"));
            Assert.Equal([$"{canonicalRedirect} canonical /old-canonical#top"], theirs["redirects"]!.AsArray().Select(r => $"{r!["entry"]} {r["site"]} {r["from"]}"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }
}
