using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Aronia.Localization;
using Aronia.Operations.Users;

namespace Aronia.Core.Tests;

/// <summary>
/// The host's own text (docs/spec/13-admin.md#the-admins-own-text): every language gives every key with the same
/// placeholders, every key the code names exists, and the language a page is in follows the person's preference, then
/// the browser's <c>Accept-Language</c>, then English.
/// </summary>
public sealed partial class HostTextTests
{
    private static readonly ResourceManager Resources = new("Aronia.Localization.HostText", typeof(HostText).Assembly);

    private static Dictionary<string, string> Catalog(string language)
    {
        var set = Resources.GetResourceSet(CultureInfo.GetCultureInfo(language), createIfNotExists: true, tryParents: false)
            ?? throw new InvalidOperationException($"No host text in '{language}'.");
        return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!, StringComparer.Ordinal);
    }

    [GeneratedRegex(@"\{(\d+)(?:[:,][^}]*)?\}")]
    private static partial Regex Placeholder();

    private static SortedSet<string> Placeholders(string text) => [.. Placeholder().Matches(text).Select(m => m.Groups[1].Value)];

    [Fact]
    public void Every_language_gives_every_key_with_the_same_placeholders()
    {
        var english = Catalog(CultureInfo.InvariantCulture.Name);
        Assert.NotEmpty(english);
        foreach (var language in UiLanguages.All.Where(l => l != UiLanguages.English))
        {
            var other = Catalog(language);
            Assert.Empty(english.Keys.Except(other.Keys).Select(k => $"{language} lacks {k}"));
            Assert.Empty(other.Keys.Except(english.Keys).Select(k => $"{language} has {k}, which English doesn't"));
            foreach (var (key, text) in english)
            {
                Assert.True(Placeholders(text).SetEquals(Placeholders(other[key])), $"'{key}' has placeholders {string.Join(",", Placeholders(text))} in English but {string.Join(",", Placeholders(other[key]))} in {language}.");
                Assert.NotEqual("", other[key].Trim());
            }
        }
    }

    [GeneratedRegex("\"((?:[A-Z][A-Za-z]*)\\.[A-Za-z0-9:.]+)\"")]
    private static partial Regex KeyLiteral();

    /// <summary>A key the code names that no catalog has fails here, not on a page in production.</summary>
    [Fact]
    public void Every_key_the_code_names_exists()
    {
        var keys = Catalog(CultureInfo.InvariantCulture.Name).Keys.ToList();
        var prefixes = keys.Select(k => k[..k.IndexOf('.', StringComparison.Ordinal)]).ToHashSet(StringComparer.Ordinal);
        var root = RepoRoot();
        var files = Directory.GetFiles(Path.Combine(root, "src", "Aronia.Identity"), "*.cs")
            .Append(Path.Combine(root, "src", "Aronia.Core", "Operations", "Users", "UserAccounts.cs"));
        var missing = new List<string>();
        foreach (var file in files)
        {
            foreach (Match match in KeyLiteral().Matches(File.ReadAllText(file)))
            {
                var literal = match.Groups[1].Value;
                var prefix = literal[..literal.IndexOf('.', StringComparison.Ordinal)];
                // A literal that starts a key (a key made from parts, "Scope." + scope) counts too.
                if (prefixes.Contains(prefix) && !keys.Any(k => k == literal || k.StartsWith(literal, StringComparison.Ordinal)))
                {
                    missing.Add($"{Path.GetFileName(file)}: {literal}");
                }
            }
        }
        Assert.Empty(missing);
    }

    [Fact]
    public void Dates_and_lists_are_written_the_language_s_way()
    {
        var at = new DateTimeOffset(2026, 12, 5, 14, 7, 0, TimeSpan.Zero);
        Assert.Equal("2026-12-05 14:07 UTC", HostText.DateTime(at, "en"));
        Assert.Equal("05.12.2026 kl. 14:07 UTC", HostText.DateTime(at, "nb"));
        Assert.Equal("05.12.2026 kl. 14.07 UTC", HostText.DateTime(at, "da"));
        Assert.Equal("2026-12-05 14:07 UTC", HostText.DateTime(at, "sv"));
        Assert.Equal("05.12.2026, 14:07 UTC", HostText.DateTime(at, "de"));
        Assert.Equal("05/12/2026 à 14:07 UTC", HostText.DateTime(at, "fr"));
        Assert.Equal("Dex, Entra or Okta", HostText.Or(["Dex", "Entra", "Okta"], "en"));
        Assert.Equal("Dex eller Entra", HostText.Or(["Dex", "Entra"], "nb"));
        Assert.Equal("Dex eller Entra", HostText.Or(["Dex", "Entra"], "da"));
        Assert.Equal("Dex eller Entra", HostText.Or(["Dex", "Entra"], "sv"));
        Assert.Equal("Dex oder Entra", HostText.Or(["Dex", "Entra"], "de"));
        Assert.Equal("Dex ou Entra", HostText.Or(["Dex", "Entra"], "fr"));
        Assert.Equal("Du er invitert til cms.example.com", HostText.Format("Email.Invitation.Subject", "nb", "cms.example.com"));
        // A language the host doesn't ship is English.
        Assert.Equal("You're invited to cms.example.com", HostText.Format("Email.Invitation.Subject", "es", "cms.example.com"));
    }

    [Theory]
    [InlineData("nb", "en-US,en;q=0.9", "nb")]
    [InlineData("en", "nb-NO", "en")]
    [InlineData("da", "en-US", "da")]
    [InlineData("sv", "en-US", "sv")]
    [InlineData("de", "en-US", "de")]
    [InlineData("fr", "en-US", "fr")]
    [InlineData(null, "nb-NO,nb;q=0.9,en;q=0.8", "nb")]
    [InlineData(null, "da-DK,en;q=0.8", "da")]
    [InlineData(null, "sv-SE,en;q=0.8", "sv")]
    [InlineData(null, "de-DE,en;q=0.8", "de")]
    [InlineData(null, "fr-FR,en;q=0.8", "fr")]
    [InlineData(null, "no", "nb")]
    [InlineData(null, "nn-NO", "nb")]
    [InlineData(null, "es-ES,es;q=0.9,nb;q=0.7,en;q=0.8", "en")]
    [InlineData(null, "es-ES,nb;q=0.5", "nb")]
    [InlineData(null, "en;q=0,nb;q=0.1", "nb")]
    [InlineData(null, "ja, *;q=0.5", "en")]
    [InlineData(null, "", "en")]
    [InlineData(null, null, "en")]
    [InlineData("es", "nb", "nb")]
    public void A_page_s_language_is_the_preference_then_the_browser_s_then_english(string? preference, string? acceptLanguage, string expected) =>
        Assert.Equal(expected, UiLanguages.Negotiate(preference, acceptLanguage));

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Can't find the repository root (Aronia.slnx).");
    }
}
