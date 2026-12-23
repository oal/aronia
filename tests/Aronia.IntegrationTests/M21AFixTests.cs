using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// M21-A's verification (done in M21-B, docs/spec/09-security.md#grant-limits-m21, "Verification fixes (M21-B)"): paths
/// that decided or wrote without the one limit check, and an escalation through service tokens.
/// </summary>
public sealed class M21AFixTests
{
    private const string Blogger = "blogger@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Blogger}:Roles:0"] = "viewer",
            ["Aronia:Access:Roles:issuer:0"] = "tokens.manage",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: configuration);
    }

    private static async Task<string> TokenForAsync(AroniaTestHost host, string user)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        var created = await host.Executor.ExecuteAsync(new CreateToken { Name = user + "'s laptop", Scopes = ["admin"] },
            new ExecutionOptions(Actor.ForUser(user, access, ["*"])), Ct);
        return created.Secret!;
    }

    private static JsonObject Grant(string role, string site, string subtree) => new() { ["role"] = role, ["site"] = site, ["subtree"] = subtree };

    private sealed record Site(string Home, string Blog, string About, string Post);

    private static async Task<Site> SiteAsync(AroniaTestHost host)
    {
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var blog = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("blog", site: "main", parent: home));
        var about = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", site: "main", parent: home));
        var post = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("first", site: "main", parent: blog));
        return new Site(home, blog, about, post);
    }

    private static async Task<HttpClient> BloggerAsync(AroniaTestHost host, Site site)
    {
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Blogger,
            ["grants"] = new JsonArray(Grant("editor", "main", site.Blog)),
        })).Expect(HttpStatusCode.Created);
        return host.CreateAuthoringClient(await TokenForAsync(host, Blogger));
    }

    private static void Refused(Reply reply) => reply.Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");

    [Fact]
    public async Task An_edit_lease_is_taken_only_where_the_actor_may_write()
    {
        // A lease holds back others' writes (Aronia:Leases:Blocking) and a takeover moves it: before, a limited author could
        // take one, and take it over, on any page they could read.
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);

        (await blogger.PostJson($"entries/{site.Post}/leases", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        Refused(await blogger.PostJson($"entries/{site.About}/leases", new JsonObject { ["target"] = "shared" }));
        Refused(await blogger.PostJson($"entries/{site.About}/leases", new JsonObject { ["target"] = "shared", ["takeOver"] = true }));
    }

    [Fact]
    public async Task A_service_token_gets_no_role_the_actor_holds_only_within_limits()
    {
        // tokens.manage everywhere and editor under /blog: a service token's roles hold everywhere, so editor isn't the
        // blogger's to give it (before, any permission held somewhere passed).
        await using var host = await StartAsync(new() { [$"Aronia:Access:Grants:{Blogger}:Roles:1"] = "issuer" });
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);

        Refused(await blogger.PostJson("tokens", new JsonObject { ["name"] = "importer", ["kind"] = "service", ["roles"] = new JsonArray("editor") }));
        (await blogger.PostJson("tokens", new JsonObject { ["name"] = "reader", ["kind"] = "service", ["roles"] = new JsonArray("viewer") }))
            .Expect(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_plan_step_that_fills_in_an_entry_it_created_is_checked_where_the_entry_is()
    {
        // The SEO field's permission comes only from a grant under one article; a plan created an article elsewhere
        // without fields first, then wrote them, and that write skipped the check.
        const string Seo = "seo-plan@example.com";
        await using var host = await StartAsync(new()
        {
            ["Aronia:Access:Roles:seoOnly:0"] = "SeoPermission",
            [$"Aronia:Access:Grants:{Seo}:Roles:0"] = "editor",
        });
        var (author, root) = await Entries.DocsRootAsync(host);
        var inside = await Entries.CreateAndPublishAsync(host, Entries.Article("inside", "Inside", author, parent: root));
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Seo,
            ["grants"] = new JsonArray(new JsonObject { ["role"] = "seoOnly", ["site"] = "docs", ["subtree"] = inside }),
        })).Expect(HttpStatusCode.Created);
        using var seo = host.CreateAuthoringClient(await TokenForAsync(host, Seo));
        JsonNode Plan(string parent, string slug) => JsonNode.Parse($$"""
            { "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b31", "changeset": { "title": "SEO {{slug}}" },
              "steps": [ { "create": "article", "key": "{{slug}}", "site": "docs", "locale": "en", "parent": "{{parent}}",
                           "fields": { "slug": "{{slug}}", "heading": "Born", "publishedOn": "2027-03-01", "author": "{{author}}", "seo": { "title": "At birth" } } } ] }
            """)!;

        Refused(await seo.PostJson("plans/apply", new JsonObject { ["plan"] = Plan(root, "outside") }));
        (await seo.PostJson("plans/apply", new JsonObject { ["plan"] = Plan(inside, "inside-child") })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Rejecting_and_unscheduling_a_changeset_need_the_right_for_every_entry_in_it()
    {
        // A rejection voids the approvals given before it, and unscheduling takes a publish off the schedule: both decide
        // about every entry in the changeset, as approving and scheduling do.
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, site.Post, changeset, new JsonObject { ["heading"] = "In the campaign" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, site.About, changeset, new JsonObject { ["heading"] = "About, edited" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);

        Refused(await blogger.PostJson($"changesets/{changeset}/reject", new JsonObject { ["comment"] = "Not this one." }));
        Assert.Equal("in_review", (string?)(await Cs.GetAsync(host, changeset))["state"]);

        (await host.Authoring.PostJson($"changesets/{changeset}/reject", new JsonObject { ["comment"] = "Back to open." })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        Refused(await blogger.PostJson($"changesets/{changeset}/unschedule", new JsonObject()));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, changeset))["state"]);
    }

    [Fact]
    public async Task A_site_limit_narrows_preview_tokens_and_what_a_changeset_shows_of_other_sites()
    {
        await using var host = await StartAsync(new()
        {
            [$"Aronia:Access:Grants:{Blogger}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Blogger}:Site"] = "main",
        });
        var site = await SiteAsync(host);
        var (_, docsRoot) = await Entries.DocsRootAsync(host);
        using var blogger = host.CreateAuthoringClient(await TokenForAsync(host, Blogger));

        // A preview token reads the site's drafts: not for a site the limit leaves out.
        (await blogger.PostJson("preview-tokens", new JsonObject { ["site"] = "docs", ["shared"] = true })).Problem(HttpStatusCode.NotFound, "not_found", "site");
        (await blogger.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created);

        // A changeset holding entries of both sites: the other site's entry is named, without its title or changes.
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, site.About, changeset, new JsonObject { ["heading"] = "About, edited" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, docsRoot, changeset, new JsonObject { ["heading"] = "Secret docs heading" }, locale: "en")).Expect(HttpStatusCode.OK);
        var view = (await blogger.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK);
        Assert.DoesNotContain("Secret docs heading", view.Json.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("About, edited", view.Json.ToJsonString(), StringComparison.Ordinal);
        var diff = (await blogger.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK);
        Assert.DoesNotContain("Secret docs heading", diff.Json.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("About, edited", diff.Json.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Limits_compare_by_what_they_limit_and_an_own_only_grant_gives_nothing()
    {
        // Lists compared by reference made every unchanged grant with types or locales look removed and added again.
        Assert.Equal(new GrantLimits { Types = ["article", "author"] }, new GrantLimits { Types = ["author", "article"] }.Normalized());
        Assert.NotEqual(new GrantLimits { Types = ["article"] }, new GrantLimits { Locales = ["article"] });
        Assert.NotEqual(new GrantLimits(), new GrantLimits { Types = [] });
        // "Own" is each holder's: one person's own entries contain nothing of another's.
        Assert.False(new GrantLimits { OwnOnly = true }.Contains(new GrantLimits { OwnOnly = true }, []));
        Assert.True(new GrantLimits { Site = "main" }.Contains(new GrantLimits { Site = "main", OwnOnly = true }, []));
    }
}
