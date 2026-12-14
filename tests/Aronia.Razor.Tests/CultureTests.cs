using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Aronia.Testing;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>Pages render in their locale's culture, so what templates write themselves speaks it (docs/spec/07-frontend.md#words-the-site-writes).</summary>
public sealed partial class CultureTests
{
    [Fact]
    public async Task A_page_renders_in_the_culture_its_locale_names()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Variant("home", "nb", "hjem", "Hjem"), Variant("jam", "nb", "syltetoy", "Syltetøy"));
        Assert.Equal("en|en|1.5", Culture(await host.GetAsync("/en/jam")));
        Assert.Equal("nb|nb|1,5", Culture(await host.GetAsync("/nb/syltetoy")));
        // A path nothing is at, and a page of the app's own, are in the path's locale too.
        Assert.Equal("nb|nb|1,5", Culture(await host.GetAsync("/nb/ingenting")));
        Assert.Equal("en|en|1.5", Culture(await host.GetAsync("/en/search?q=jam")));
    }

    [Fact]
    public async Task The_site_chooses_the_culture_of_a_locale_or_none()
    {
        await using (var host = await SiteHost.StartAsync(o => o.Culture = r => r.Locale == "en" ? CultureInfo.GetCultureInfo("en-GB") : null)
            .SeededAsync(Variant("home", "nb", "hjem", "Hjem"), Variant("jam", "nb", "syltetoy", "Syltetøy")))
        {
            Assert.Equal("en-GB|en-GB|1.5", Culture(await host.GetAsync("/en/jam")));
            Assert.Equal(Ambient, Culture(await host.GetAsync("/nb/syltetoy")));
        }
        await using (var host = await SiteHost.StartAsync(o => o.Culture = null).SeededAsync(Variant("home", "nb", "hjem", "Hjem"), Variant("jam", "nb", "syltetoy", "Syltetøy")))
        {
            Assert.Equal(Ambient, Culture(await host.GetAsync("/nb/syltetoy")));
        }
    }

    [Fact]
    public async Task The_error_page_is_in_the_paths_culture()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Page("orphan", "lost", "home", "Lost"), Variant("home", "nb", "hjem", "Hjem"), Variant("lost", "nb", "tapt", "Tapt"));
        await using var live = await host.RestartAsync(new Dictionary<string, string?>(Public) { ["Aronia:Environment"] = "test", ["Aronia:Authoring:DevelopmentToken"] = null });
        var error = await live.GetAsync("/nb/tapt");
        Assert.Equal(HttpStatusCode.InternalServerError, error.Status);
        Assert.Contains("<h1>Something broke</h1>", error.Text, StringComparison.Ordinal);
        Assert.Equal("nb|nb|1,5", Culture(error));
    }

    [Fact]
    public async Task A_choice_that_fails_fails_the_page_like_any_other_part_of_it()
    {
        await using var host = await SiteHost.StartAsync(o => o.Culture = _ => throw new InvalidOperationException("No culture for this page.")).SeededAsync();
        // In development, the exception page says what went wrong.
        var page = await host.GetAsync("/en/jam");
        Assert.Equal(HttpStatusCode.InternalServerError, page.Status);
        Assert.Contains("No culture for this page.", WebUtility.HtmlDecode(page.Text), StringComparison.Ordinal);
    }

    [Fact]
    public void A_locale_is_the_culture_of_its_name_when_dotnet_knows_one()
    {
        Assert.Equal("nb", RazorSiteOptions.CultureOf("nb")?.Name);
        Assert.Equal("en-GB", RazorSiteOptions.CultureOf("en-GB")?.Name);
        Assert.Null(RazorSiteOptions.CultureOf("not-a-culture-at-all"));
        Assert.Null(RazorSiteOptions.CultureOf(""));
    }

    /// <summary>What a page writes in the host's own culture.</summary>
    private static string Ambient => $"{CultureInfo.CurrentCulture.Name}|{CultureInfo.CurrentUICulture.Name}|{1.5.ToString(CultureInfo.CurrentCulture)}";

    private static string Culture(Reply page) => CultureProbe().Match(page.Text) is { Success: true } match ? match.Groups[1].Value : throw new InvalidOperationException(page.Text);

    [GeneratedRegex("<footer id=\"culture\">([^<]*)</footer>")]
    private static partial Regex CultureProbe();
}
