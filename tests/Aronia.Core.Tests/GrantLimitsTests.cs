using Aronia.Operations;
using Aronia.Operations.Access;

namespace Aronia.Core.Tests;

/// <summary>Grant limits as rules (docs/spec/09-security.md#grant-limits-m21, ADR 0033): coverage, "no narrower", and how grants combine.</summary>
public sealed class GrantLimitsTests
{
    private static readonly Guid Blog = Guid.CreateVersion7();
    private static readonly Guid Post = Guid.CreateVersion7();
    private static readonly Guid About = Guid.CreateVersion7();

    private static readonly Role[] Roles =
    [
        new("admin", ["*"]),
        new("editor", ["content.read", "content.write", "content.publish", "content.delete", "changesets.approve", "assets.upload"]),
        new("viewer", ["content.read"]),
    ];

    private static EntryPlace At(Guid entry, IReadOnlyList<Guid> above, string? site = "main", string type = "landingPage", string? createdBy = "kari", params string?[] locales) =>
        new(entry, site, type, locales.Length == 0 ? [null] : locales, createdBy, [entry, .. above]);

    [Fact]
    public void Limits_within_a_grant_all_apply()
    {
        var limits = new GrantLimits { Site = "main", Subtree = Blog, Types = ["landingPage"], Locales = ["en"], OwnOnly = true };
        Assert.True(limits.Covers(At(Post, [Blog], locales: "en"), "kari"));
        Assert.False(limits.Covers(At(Post, [Blog], locales: "nb"), "kari"));
        // A locale limit never covers the invariant part.
        Assert.False(limits.Covers(At(Post, [Blog]), "kari"));
        Assert.False(limits.Covers(At(Post, [Blog], locales: "en"), "ola"));
        Assert.False(limits.Covers(At(Post, [Blog], type: "article", locales: "en"), "kari"));
        Assert.False(limits.Covers(At(About, [], locales: "en"), "kari"));
        Assert.False(limits.Covers(At(Post, [Blog], site: "docs", locales: "en"), "kari"));
        // The subtree's own page is in it.
        Assert.True(new GrantLimits { Subtree = Blog }.Covers(At(Blog, []), "kari"));
        // An entry of no site isn't in a site.
        Assert.False(new GrantLimits { Site = "main" }.Covers(At(Post, [], site: null), "kari"));
        Assert.True(GrantLimits.None.Covers(At(Post, [], site: null), "kari"));
    }

    [Fact]
    public void Across_grants_any_one_covering_the_entry_allows_it()
    {
        var actor = new Actor(ActorKind.User, "kari", "Kari", null, ["*"])
        {
            Grants = AccessRules.EffectiveGrants(
                [new GrantedRole("editor", new GrantLimits { Subtree = Blog }), new GrantedRole("editor", new GrantLimits { Types = ["author"] }), new GrantedRole("viewer", GrantLimits.None)],
                Roles, ["*"]),
        };
        Assert.True(actor.MayAt("content.write", At(Post, [Blog])));
        Assert.True(actor.MayAt("content.write", At(Guid.CreateVersion7(), [], site: null, type: "author")));
        Assert.False(actor.MayAt("content.write", At(About, [])));
        // Reading comes from the unlimited grant.
        Assert.True(actor.MayAt("content.read", At(About, [])));
        Assert.False(actor.HasPermissionEverywhere("content.write"));
        Assert.True(actor.HasPermissionEverywhere("content.read"));
    }

    [Fact]
    public void A_limited_grant_gives_content_permissions_only_and_unlimited_grants_need_no_grants_list()
    {
        Assert.Null(AccessRules.EffectiveGrants([new GrantedRole("admin", GrantLimits.None)], Roles, ["*"]));
        var limitedAdmin = AccessRules.EffectiveGrants([new GrantedRole("admin", new GrantLimits { Site = "docs" })], Roles, ["*"])!;
        var grant = Assert.Single(limitedAdmin);
        Assert.True(grant.Allows("content.publish"));
        Assert.True(grant.Allows("SeoPermission"));
        Assert.False(grant.Allows("users.manage"));
        Assert.False(grant.Allows("roles.manage"));
        Assert.False(grant.Allows("schema.apply"));
        var somewhere = AccessRules.GrantedSomewhere([new GrantedRole("admin", new GrantLimits { Site = "docs" })], Roles);
        Assert.DoesNotContain("users.manage", somewhere);
        Assert.DoesNotContain("*", somewhere);
        Assert.Contains("content.write", somewhere);
        // A token's scopes narrow each grant.
        var reading = AccessRules.EffectiveGrants([new GrantedRole("editor", new GrantLimits { Subtree = Blog })], Roles, ["content:read"])!;
        Assert.False(Assert.Single(reading).Allows("content.write"));
    }

    [Fact]
    public void A_site_limit_narrows_reading()
    {
        var actor = new Actor(ActorKind.User, "kari", "Kari", null, ["*"])
        {
            Grants = AccessRules.EffectiveGrants([new GrantedRole("editor", new GrantLimits { Site = "main" })], Roles, ["*"]),
        };
        Assert.True(actor.ReadsSite("main"));
        Assert.False(actor.ReadsSite("docs"));
        Assert.True(actor.ReadsSite(null));
        Assert.Equal(["main"], actor.ReadableSites);
        // A subtree limit doesn't narrow reading.
        var subtree = actor with { Grants = AccessRules.EffectiveGrants([new GrantedRole("editor", new GrantLimits { Subtree = Blog })], Roles, ["*"]) };
        Assert.True(subtree.ReadsSite("docs"));
        Assert.Null(subtree.ReadableSites);
    }

    [Fact]
    public void Contains_is_no_narrower()
    {
        var blog = new GrantLimits { Site = "main", Subtree = Blog };
        Assert.True(GrantLimits.None.Contains(blog, []));
        Assert.True(blog.Contains(blog, [Blog]));
        // A page under /blog is inside it, by its chain.
        Assert.True(blog.Contains(new GrantLimits { Site = "main", Subtree = Post }, [Post, Blog]));
        Assert.False(blog.Contains(new GrantLimits { Site = "main", Subtree = About }, [About]));
        Assert.False(blog.Contains(new GrantLimits { Site = "main" }, []));
        Assert.False(blog.Contains(GrantLimits.None, []));
        Assert.True(blog.Contains(new GrantLimits { Site = "main", Subtree = Blog, Types = ["landingPage"], OwnOnly = true }, [Blog]));
        var own = new GrantLimits { OwnOnly = true };
        Assert.False(own.Contains(GrantLimits.None, []));
        // Another person's own entries aren't the giver's (M21-B's verification): own-only contains nothing to give.
        Assert.False(own.Contains(new GrantLimits { OwnOnly = true, Locales = ["en"] }, []));
        Assert.False(own.Contains(own, []));
        var en = new GrantLimits { Locales = ["en"] };
        Assert.False(en.Contains(new GrantLimits { Locales = ["en", "nb"] }, []));
        Assert.True(new GrantLimits { Types = ["a", "b"] }.Contains(new GrantLimits { Types = ["b"] }, []));
    }

    [Fact]
    public void Keys_are_stable_and_empty_without_limits()
    {
        Assert.Equal("", GrantLimits.None.Key);
        Assert.Equal(new GrantLimits { Types = ["b", "a", "a"] }.Normalized().Key, new GrantLimits { Types = ["a", "b"] }.Normalized().Key);
        Assert.NotEqual(new GrantLimits { Site = "main" }.Key, new GrantLimits { Site = "main", OwnOnly = true }.Key);
    }
}
