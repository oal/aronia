using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Razor.Tests.Site;

namespace Aronia.Razor.Tests;

/// <summary>Component views that a package brings, and the site's own view winning over them.</summary>
public sealed class PackageViewTests
{
    private const string QuoteViewMarkup = """
        using Aronia.Razor;
        using Aronia.Reading;
        using Aronia.Razor.Tests.Site;
        using Microsoft.AspNetCore.Components;
        using Microsoft.AspNetCore.Components.Rendering;

        [Include("By", "Editor")]
        public sealed class {{Name}} : ComponentView<Quote>
        {
            protected override void BuildRenderTree(RenderTreeBuilder builder)
            {
                builder.OpenElement(0, "div");
                builder.AddAttribute(1, "class", "package-quote");
                builder.AddContent(2, "Package quote");
                builder.CloseElement();
            }
        }
        """;

    private static string QuoteView(string name) => QuoteViewMarkup.Replace("{{Name}}", name, StringComparison.Ordinal);

    [Fact]
    public async Task A_package_view_renders_a_component_the_site_has_no_view_for()
    {
        var package = TestPackage.Compile("PackageAside", TestPackage.View("AsideView", "Aside", "package-aside"));
        await using var host = await SiteHost.StartAsync(more: cms => cms.AddComponentViews(package));
        await host.SeedAsync(SiteHost.Page("home", "home", null, "Home",
            "\"sections\": [ { \"type\": \"aside\", \"key\": \"a\", \"fields\": { \"text\": \"From a package\" } } ]"));

        var page = await host.GetAsync("/en");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("class=\"package-aside\"", page.Text, StringComparison.Ordinal);
        var map = host.Services.GetRequiredService<TemplateMap>();
        Assert.Equal(package.GetType("AsideView", throwOnError: true), map.Current.Views[typeof(Aside)]);
    }

    [Fact]
    public async Task A_sites_view_replaces_a_packages_view_for_the_same_type()
    {
        var package = TestPackage.Compile("PackageQuote", QuoteView("PackageQuoteView"));
        await using var host = await SiteHost.StartAsync(more: cms => cms.AddComponentViews(package)).SeededAsync();

        var story = await host.GetAsync("/en/jam");
        Assert.Equal(HttpStatusCode.OK, story.Status);
        Assert.Contains("<blockquote>Inside (Nora)</blockquote>", story.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("package-quote", story.Text, StringComparison.Ordinal);
        var map = host.Services.GetRequiredService<TemplateMap>();
        Assert.Equal(typeof(QuoteView), map.Current.Views[typeof(Quote)]);
        var paths = map.Current.Includes.Declared.Where(d => d.Model == typeof(Quote)).Select(d => string.Join(".", d.Path)).ToList();
        Assert.Contains("By", paths);
        Assert.DoesNotContain("By.Editor", paths);
    }

    [Fact]
    public async Task Two_packages_with_a_view_for_one_type_are_refused()
    {
        var one = TestPackage.Compile("PackageOne", TestPackage.View("AsideView", "Aside", "package-one"));
        var two = TestPackage.Compile("PackageTwo", TestPackage.View("AsideView", "Aside", "package-two"));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() =>
            SiteHost.StartAsync(more: cms => cms.AddComponentViews(one).AddComponentViews(two)));
        var message = refused.ToString();
        Assert.Contains(one.GetName().Name!, message, StringComparison.Ordinal);
        Assert.Contains(two.GetName().Name!, message, StringComparison.Ordinal);
        Assert.Contains("are both component views for Aside", message, StringComparison.Ordinal);
        Assert.Contains("A view in the site replaces a package's.", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sites_view_settles_two_packages_with_a_view_for_one_type()
    {
        var one = TestPackage.Compile("PackageOne", QuoteView("PackageOneQuoteView"));
        var two = TestPackage.Compile("PackageTwo", QuoteView("PackageTwoQuoteView"));
        await using var host = await SiteHost.StartAsync(more: cms => cms.AddComponentViews(one).AddComponentViews(two)).SeededAsync();

        var story = await host.GetAsync("/en/jam");
        Assert.Equal(HttpStatusCode.OK, story.Status);
        Assert.Contains("<blockquote>Inside (Nora)</blockquote>", story.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("package-quote", story.Text, StringComparison.Ordinal);
        var map = host.Services.GetRequiredService<TemplateMap>();
        Assert.Equal(typeof(QuoteView), map.Current.Views[typeof(Quote)]);
        Assert.DoesNotContain(map.Current.Includes.Declared, d => d.Model == typeof(Quote) && d.Path.Count > 1);
    }

    [Fact]
    public async Task A_page_template_in_a_package_is_refused()
    {
        var package = TestPackage.Compile("PackagePage", TestPackage.Page("HomePage", "Home"));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => SiteHost.StartAsync(more: cms => cms.AddComponentViews(package)));
        var message = refused.ToString();
        Assert.Contains(package.GetName().Name!, message, StringComparison.Ordinal);
        Assert.Contains("HomePage", message, StringComparison.Ordinal);
        Assert.Contains("A package brings component views only.", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_template_in_an_assembly_registered_both_ways_is_refused()
    {
        var package = TestPackage.Compile("PackagePage", TestPackage.Page("HomePage", "Home"));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => SiteHost.StartAsync(
            configure: o => o.Assemblies.Add(package),
            more: cms => cms.AddComponentViews(package)));
        var message = refused.ToString();
        Assert.Contains(package.GetName().Name!, message, StringComparison.Ordinal);
        Assert.Contains("HomePage", message, StringComparison.Ordinal);
        Assert.Contains("A package brings component views only.", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_assembly_registered_both_ways_with_views_only_counts_as_the_sites()
    {
        var both = TestPackage.Compile("RegisteredBothWays", TestPackage.View("AsideView", "Aside", "site-aside"));
        var other = TestPackage.Compile("OtherPackage", TestPackage.View("AsideView", "Aside", "package-aside"));
        await using var host = await SiteHost.StartAsync(
            configure: o => o.Assemblies.Add(both),
            more: cms => cms.AddComponentViews(both).AddComponentViews(other)).SeededAsync();

        var page = await host.GetAsync("/en");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("class=\"site-aside\"", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("package-aside", page.Text, StringComparison.Ordinal);
        var map = host.Services.GetRequiredService<TemplateMap>();
        Assert.Equal(both.GetType("AsideView", throwOnError: true), map.Current.Views[typeof(Aside)]);
    }

    [Fact]
    public async Task A_package_whose_views_are_not_registered_is_not_seen()
    {
        var package = TestPackage.Compile("UnregisteredPackage", TestPackage.View("AsideView", "Aside", "package-aside"));
        await using var host = await SiteHost.StartAsync().SeededAsync();

        var page = await host.GetAsync("/en");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain("package-aside", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Unseen", page.Text, StringComparison.Ordinal);
        var map = host.Services.GetRequiredService<TemplateMap>();
        Assert.False(map.Current.Views.ContainsKey(typeof(Aside)));
        Assert.Null(map.ViewFor(typeof(Aside)));
        Assert.Contains(typeof(Aside), map.Missing().Components);
    }

    [Fact]
    public async Task A_packages_without_view_attribute_is_honoured_at_startup()
    {
        var package = TestPackage.Compile("PackageWithoutView", """
            using Aronia.Razor;
            using Aronia.Razor.Tests.Site;
            [assembly: WithoutView(typeof(Aside))]
            """);
        var logs = new Logged();
        await using var host = await SiteHost.StartAsync(more: cms =>
        {
            cms.AddComponentViews(package);
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        });
        var map = host.Services.GetRequiredService<TemplateMap>();
        Assert.DoesNotContain(typeof(Aside), map.Missing().Components);
        Assert.Null(map.ViewFor(typeof(Aside)));
        Assert.DoesNotContain(logs.Lines, line => line.Contains("Aside", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_package_view_for_a_type_outside_the_model_adds_nothing_to_includes()
    {
        var package = TestPackage.Compile("ForeignPackage", """
            using Aronia;
            using Aronia.Razor;
            using Aronia.Reading;
            using Microsoft.AspNetCore.Components.Rendering;
            public sealed record Foreign : IComponent;
            [Include("By")]
            public sealed class ForeignView : ComponentView<Foreign>
            {
                protected override void BuildRenderTree(RenderTreeBuilder builder) { }
            }
            """);
        await using var host = await SiteHost.StartAsync(more: cms => cms.AddComponentViews(package));
        var map = host.Services.GetRequiredService<TemplateMap>();
        Assert.DoesNotContain(map.Current.Includes.Declared, d => d.Model.Assembly == package);
    }

    [Fact]
    public async Task Abstract_and_open_generic_page_templates_in_a_package_are_ignored()
    {
        var package = TestPackage.Compile("PackageBases", """
            using Aronia.Razor;
            using Aronia.Razor.Tests.Site;
            public abstract class BasePage : PageTemplate<Home>;
            public class GenericPage<T> : PageTemplate<T> where T : class;
            """);
        await using var host = await SiteHost.StartAsync(more: cms => cms.AddComponentViews(package));
        var map = host.Services.GetRequiredService<TemplateMap>();
        Assert.DoesNotContain(map.Current.Templates.Values, view => view.Assembly == package);
    }

    private sealed class Logged : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task A_package_view_for_the_exact_type_wins_before_a_site_view_for_an_interface()
    {
        var package = TestPackage.Compile("PackageAside", TestPackage.View("AsideView", "Aside", "package-aside"));
        var siteViews = TestPackage.Compile("SiteViews", TestPackage.View("SectionView", "ISection", "site-section"));
        await using var host = await SiteHost.StartAsync(configure: o => o.Assemblies.Add(siteViews), more: cms => cms.AddComponentViews(package));
        await host.SeedAsync(SiteHost.Page("home", "home", null, "Home",
            "\"sections\": [ { \"type\": \"aside\", \"key\": \"a\", \"fields\": { \"text\": \"From a package\" } } ]"));

        var page = await host.GetAsync("/en");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("class=\"package-aside\"", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("site-section", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_site_view_for_the_exact_type_wins_before_a_package_view_for_an_interface()
    {
        var package = TestPackage.Compile("PackageSections", TestPackage.View("SectionView", "ISection", "package-section"));
        await using var host = await SiteHost.StartAsync(more: cms => cms.AddComponentViews(package)).SeededAsync();

        var story = await host.GetAsync("/en/jam");
        Assert.Equal(HttpStatusCode.OK, story.Status);
        Assert.Contains("<blockquote>Inside (Nora)</blockquote>", story.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("package-section", story.Text, StringComparison.Ordinal);
        var map = host.Services.GetRequiredService<TemplateMap>();
        Assert.Equal(typeof(QuoteView), map.Current.Views[typeof(Quote)]);
    }
}
