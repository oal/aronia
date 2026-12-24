using Aronia.Content;
using Aronia.Problems;

namespace Aronia.Core.Tests;

public sealed class FractionalIndexTests
{
    [Fact]
    public void Appending_keeps_keys_in_order()
    {
        string? last = null;
        var keys = new List<string>();
        for (var i = 0; i < 200; i++)
        {
            last = FractionalIndex.Between(last, null);
            keys.Add(last);
        }
        Assert.Equal(keys, keys.Order(StringComparer.Ordinal));
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public void There_is_always_room_between_two_keys()
    {
        var a = FractionalIndex.Between(null, null);
        var b = FractionalIndex.Between(a, null);
        for (var i = 0; i < 100; i++)
        {
            var middle = FractionalIndex.Between(a, b);
            Assert.True(string.CompareOrdinal(a, middle) < 0 && string.CompareOrdinal(middle, b) < 0);
            b = middle;
        }
    }

    [Fact]
    public void Ten_thousand_appends_or_prepends_keep_keys_short_and_in_order()
    {
        // v1 readiness: appending halved the room after the last key, so keys grew by about a digit per six appends
        // (10 000 appends made 2 000-digit keys, every one stored in the tree's index and its cursors).
        foreach (var append in new[] { true, false })
        {
            var keys = new List<string> { FractionalIndex.Between(null, null) };
            for (var i = 0; i < 10_000; i++)
            {
                var key = append ? FractionalIndex.Between(keys[^1], null) : FractionalIndex.Between(null, keys[0]);
                if (append)
                {
                    keys.Add(key);
                }
                else
                {
                    keys.Insert(0, key);
                }
            }
            Assert.Equal(keys, keys.Order(StringComparer.Ordinal));
            Assert.Equal(keys.Count, keys.Distinct().Count());
            Assert.True(keys.Max(k => k.Length) <= 3, $"{(append ? "append" : "prepend")}: the longest key has {keys.Max(k => k.Length)} digits");
            Assert.DoesNotContain(keys, k => k[^1] == '0');
        }
    }

    [Fact]
    public void Stepping_past_the_last_room_widens_the_key_by_three_digits()
    {
        Assert.Equal("zzz001", FractionalIndex.Between("zzz", null));
        Assert.Equal("000zzz", FractionalIndex.Between(null, "001"));
        Assert.Equal("W", FractionalIndex.Between("Vzz", null));
        Assert.Equal("Vk3T9", FractionalIndex.Between("Vk3T8", null));
        Assert.Equal("Uzz", FractionalIndex.Between(null, "V"));
        // An imported key with a character that isn't a base-62 digit still gets a key after (and before) it.
        Assert.True(string.CompareOrdinal("a-b", FractionalIndex.Between("a-b", null)) < 0);
        Assert.True(string.CompareOrdinal(FractionalIndex.Between(null, "a-b"), "a-b") < 0);
    }

    [Fact]
    public void Keys_made_by_the_old_halving_still_order_and_interleave_with_new_ones()
    {
        // The keys the halving appends made (stored in existing sites): new keys go after, before and between them.
        string? last = null;
        var old = new List<string>();
        for (var i = 0; i < 300; i++)
        {
            last = OldBetween(last, null);
            old.Add(last);
        }
        var prepended = OldBetween(null, OldBetween(null, OldBetween(null, old[0])));
        var keys = new List<string>([prepended, .. old]);
        for (var i = 0; i < 50; i++)
        {
            keys.Add(FractionalIndex.Between(keys[^1], null));
            keys.Insert(0, FractionalIndex.Between(null, keys[0]));
        }
        Assert.Equal(keys, keys.Order(StringComparer.Ordinal));
        for (var i = 0; i < keys.Count - 1; i += 7)
        {
            var middle = FractionalIndex.Between(keys[i], keys[i + 1]);
            Assert.True(string.CompareOrdinal(keys[i], middle) < 0 && string.CompareOrdinal(middle, keys[i + 1]) < 0, $"{keys[i]} < {middle} < {keys[i + 1]}");
        }
        Assert.True(keys[^1].Length <= old[^1].Length + 3);
    }

    /// <summary>The halving Between that made the keys of existing sites (before the step for open-ended keys).</summary>
    private static string OldBetween(string? before, string? after)
    {
        const string digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        string Midpoint(string a, string? b)
        {
            if (b is not null)
            {
                var n = 0;
                while (n < b.Length && (n < a.Length ? a[n] : '0') == b[n])
                {
                    n++;
                }
                if (n > 0)
                {
                    return b[..n] + Midpoint(n < a.Length ? a[n..] : "", b[n..]);
                }
            }
            var digitA = a.Length > 0 ? digits.IndexOf(a[0], StringComparison.Ordinal) : 0;
            var digitB = b is { Length: > 0 } ? digits.IndexOf(b[0], StringComparison.Ordinal) : digits.Length;
            if (digitB - digitA > 1)
            {
                return digits[(digitA + digitB + 1) / 2].ToString();
            }
            if (b is { Length: > 1 })
            {
                return b[..1];
            }
            return digits[digitA] + Midpoint(a.Length > 0 ? a[1..] : "", null);
        }
        return Midpoint(before ?? "", after?.TrimEnd('0'));
    }

    [Fact]
    public void Keys_written_outside_aronia_ending_in_zero_or_repeating_still_work_or_are_a_typed_conflict()
    {
        // v1 readiness #12: a stored key ending in '0' (a bulk import's) made Between throw, a 500.
        foreach (var (low, high) in new (string?, string?)[] { ("a0", null), ("a0", "a1"), (null, "b0"), ("a", "b0"), ("a10", "a2"), ("a", "a10") })
        {
            var key = FractionalIndex.Between(low, high);
            Assert.True(low is null || string.CompareOrdinal(low, key) < 0, $"{low} < {key}");
            Assert.True(high is null || string.CompareOrdinal(key, high) < 0, $"{key} < {high}");
            Assert.NotEqual('0', key[^1]);
        }
        foreach (var (low, high) in new[] { ("b", "b0"), ("b", "b"), ("b1", "b1"), ("", "0") })
        {
            var refused = Assert.Throws<ProblemException>(() => FractionalIndex.Between(low, high));
            Assert.Equal("noRoomBetween", refused.Problem.Reason);
        }
    }
}

public sealed class RoutePathsTests
{
    private static readonly SiteDefinition Single = new("main", ["en"], UrlStrategy.SingleLocale);
    private static readonly SiteDefinition Prefixed = new("docs", ["en", "nb"], UrlStrategy.LocalePrefix);

    [Fact]
    public void Tree_paths_follow_the_parent()
    {
        Assert.Equal("/", RoutePaths.TreePath(Single, "en", null, "home"));
        Assert.Equal("/about", RoutePaths.TreePath(Single, "en", "/", "about"));
        Assert.Equal("/about/team", RoutePaths.TreePath(Single, "en", "/about", "team"));
        Assert.Equal("/nb", RoutePaths.TreePath(Prefixed, "nb", null, "home"));
        Assert.Equal("/nb/om", RoutePaths.TreePath(Prefixed, "nb", "/nb", "om"));
    }

    [Theory]
    [InlineData("/", "/")]
    [InlineData("", null)]
    [InlineData("about", "/about")]
    [InlineData("/about/", "/about")]
    [InlineData("/about?x=1", "/about")]
    [InlineData("/a//b", null)]
    [InlineData("//", null)]
    [InlineData("//?x=1", null)]
    [InlineData("/a/../b", null)]
    public void Requested_paths_are_normalised(string input, string? expected) =>
        Assert.Equal(expected, RoutePaths.Normalize(input));

    [Theory]
    [InlineData("/About", "/about")]
    [InlineData("/BLÅBÆR", "/blåbær")]
    [InlineData("/ÜBER", "/über")]
    [InlineData("/enc%2FODED/å%FF", "/enc%2Foded/å%FF")]
    public void Lower_casing_is_invariant_and_leaves_decoded_percent_escapes_as_they_are(string input, string expected) =>
        Assert.Equal(expected, RoutePaths.LowerInvariant(input));

    [Theory]
    [InlineData("/nb-NO/Guide", "/nb-NO/guide")]
    [InlineData("/nb-no/guide", "/nb-NO/guide")]
    [InlineData("/NB-NO/Veileder", "/nb-NO/veileder")]
    [InlineData("/NB-NO", "/nb-NO")]
    [InlineData("/en/Guide", "/en/guide")]
    [InlineData("/EN/Guide", "/en/guide")]
    [InlineData("/other/Guide", "/other/guide")]
    public void Folded_paths_keep_the_locale_prefix_the_site_writes(string input, string expected) =>
        Assert.Equal(expected, RoutePaths.FoldedPath(new SiteDefinition("docs", ["en", "nb-NO"], UrlStrategy.LocalePrefix), input));

    [Theory]
    [InlineData("/Guide", "/guide")]
    [InlineData("/nb-no/Guide", "/nb-NO/guide")]
    [InlineData("/en-gb/Guide", "/en-gb/guide")]
    public void Folded_paths_use_the_prefix_a_strategy_gives(string input, string expected) =>
        Assert.Equal(expected, RoutePaths.FoldedPath(new SiteDefinition("docs", ["en-GB", "nb-NO"], UrlStrategy.LocalePrefixExceptDefault), input));

    [Fact]
    public void A_folded_path_equal_to_the_asked_one_is_null() =>
        Assert.All(new[] { "/nb-NO/guide", "/en/guide", "/Guide".ToLowerInvariant() }, path => Assert.Null(RoutePaths.FoldedPath(new SiteDefinition("docs", ["en", "nb-NO"], UrlStrategy.LocalePrefix), path)));
}

public sealed class EntryRefTests
{
    [Fact]
    public void Parses_ids_with_versions_and_locales()
    {
        var id = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        Assert.Equal(new EntryRef(id), EntryRef.Parse(id.ToString()));
        Assert.Equal(new EntryRef(id, version), EntryRef.Parse($"{id}@{version}"));
        Assert.Equal(new EntryRef(id, Locale: "nb"), EntryRef.Parse($"{id}:nb"));
    }

    [Fact]
    public void Paths_are_not_supported_yet()
    {
        var ex = Assert.Throws<ProblemException>(() => EntryRef.Parse("/en/news/hello"));
        Assert.Equal("badRef", ex.Problem.Reason);
    }
}

/// <summary>Sync's scrub of [PersonalData] values (M10-B2): a value that publishes, never one the model refuses.</summary>
public sealed class ScrubTests
{
    [Fact]
    public void Scrubbing_puts_a_placeholder_a_default_or_null_in_personal_data()
    {
        var schema = TestSchemas.With("sha256:scrub",
            ("{ \"key\": \"heading\",", "{ \"key\": \"heading\", \"personalData\": true,"),
            ("{ \"key\": \"summary\",", "{ \"key\": \"summary\", \"personalData\": true, \"personalDataPlaceholder\": \"anon-{hash}\","),
            ("{ \"key\": \"tagline\",", "{ \"key\": \"tagline\", \"personalData\": true,"),
            ("{ \"key\": \"minutes\",", "{ \"key\": \"minutes\", \"personalData\": true,"),
            ("{ \"key\": \"rating\",", "{ \"key\": \"rating\", \"personalData\": true,"));
        var entry = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90");
        var item = new Sync.SyncItem(entry, "article", "main", Live: true, Deleted: false)
        {
            Invariant = new System.Text.Json.Nodes.JsonObject
            {
                ["heading"] = "Kari Nordmann", ["summary"] = "Kari's notes", ["tagline"] = "Kari says hi", ["minutes"] = 5, ["rating"] = 4.5, ["featured"] = true,
            },
        };

        var scrubbed = Sync.SyncItems.Scrub(schema.FindType("article")!, item).Invariant!;
        // A required text field: scrubbed-{8 hex}, cut to its maximum length (10).
        Assert.Equal("scrubbed-", ((string)scrubbed["heading"]!)[..9]);
        Assert.Equal(10, ((string)scrubbed["heading"]!).Length);
        // The declared placeholder, its {hash} stable per entry and field.
        Assert.Matches("^anon-[0-9a-f]{8}$", (string)scrubbed["summary"]!);
        Assert.Equal((string?)scrubbed["summary"], (string?)Sync.SyncItems.Scrub(schema.FindType("article")!, item).Invariant!["summary"]);
        // A field that can't be null gets its default; a nullable one null; others stay.
        Assert.Equal("Hi", (string?)scrubbed["tagline"]);
        Assert.Equal(0, (int)scrubbed["minutes"]!);
        Assert.Null(scrubbed["rating"]);
        Assert.True((bool)scrubbed["featured"]!);
        Assert.DoesNotContain(FieldValues.Check(schema.FindType("article")!.Invariant, scrubbed, schema), i => i.Path is "/fields/heading" or "/fields/summary" or "/fields/tagline" or "/fields/minutes");
    }
}
