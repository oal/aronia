using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Reading;
using Aronia.Storage;
using Aronia.Webhooks;
using System.Reflection;

namespace Aronia.Razor;

/// <summary>How the host renders its site (<see cref="RazorSiteExtensions.AddRazorSite{TApp}"/>).</summary>
public sealed class RazorSiteOptions
{
    internal RazorSiteOptions(Type app)
    {
        App = app;
        Assemblies = [app.Assembly];
    }

    /// <summary>The site's document, its <c>App.razor</c>.</summary>
    internal Type App { get; }

    /// <summary>Where templates and component views are looked for: the assembly of <c>App.razor</c>, and any added here.</summary>
    public IList<Assembly> Assemblies { get; }

    /// <summary>
    /// The site to render, by id, for a host that serves several. Without it the request's host name picks one (its origin
    /// or an alias), and a preview shows the site its token is for.
    /// </summary>
    public string? Site { get; set; }

    /// <summary>
    /// The visibility groups the request's visitor may read: the app signs people in with ASP.NET Core, and this says what
    /// its user means here. Null for a visitor who isn't signed in, an empty list for one in no group (they see what is for
    /// anyone signed in). What they get is never stored by a shared cache, and pages vary by <c>Cookie</c>.
    /// </summary>
    public Func<HttpContext, ValueTask<IReadOnlyCollection<string>?>>? VisitorGroups { get; set; }

    /// <summary>
    /// The authentication scheme visitors sign in with (docs/spec/07-frontend.md#members-only-content): a members-only page
    /// a visitor isn't admitted to is answered with its <c>Challenge</c> (not signed in) or <c>Forbid</c> (signed in, not in
    /// a group that admits them). Null answers a plain <c>401</c> or <c>403</c>: never the app's default scheme, which may be
    /// the CMS's own sign-in.
    /// </summary>
    public string? VisitorScheme { get; set; }

    /// <summary>
    /// Answers a members-only page the visitor isn't admitted to in place of the challenge or forbid: a "sign in to read this"
    /// page of the app's own, say (with <see cref="Reading.ResolvedRestricted.SignedIn"/> and what the page needs in
    /// <see cref="Reading.ResolvedRestricted.Visibility"/>). The response is <c>private, no-store</c> before it runs,
    /// and stays <c>private</c> or <c>no-store</c> whatever it sets.
    /// </summary>
    public Func<HttpContext, Reading.ResolvedRestricted, Task>? OnRestricted { get; set; }

    /// <summary>
    /// The pages an editor hid from search engines, by entry id, left out of <c>sitemap.xml</c>. It is asked once per locale
    /// with a reader in that locale, whose cache tags the sitemap then carries. The page's own <c>noindex</c> is
    /// <see cref="PageHead"/>'s.
    /// </summary>
    public Func<SiteReader, CancellationToken, Task<IReadOnlyCollection<Guid>>>? HiddenFromSearch { get; set; }

    /// <summary>The site's name in the pages' structured data and in <c>og:site_name</c>, as search results and link previews may show it.</summary>
    public string? SiteName { get; set; }

    /// <summary>
    /// The share image for pages whose <see cref="PageHead.Image"/> is null or has no URL: <c>og:image</c> with its
    /// text alternative and size, and a large Twitter card. It follows the same URL rules as <see cref="PageHead.Image"/>:
    /// a relative URL is made absolute on the content locale's origin, an absolute one is kept, and a site with no origin
    /// writes no image tags.
    /// </summary>
    public ShareImage? DefaultShareImage { get; set; }

    /// <summary>
    /// Who publishes the site, in the pages' structured data, as schema.org describes an <c>Organization</c>:
    /// <c>new JsonObject { ["@type"] = "Organization", ["name"] = "Example AS" }</c>. Relative string <c>url</c>,
    /// <c>logo</c> and <c>image</c> values are made absolute on each page's origin, so one organization serves a host with
    /// several origins.
    /// </summary>
    public JsonObject? Organization { get; set; }

    /// <summary>
    /// Whether pages have structured data (docs/spec/07-frontend.md#structured-data): a graph of the site and the page, with what
    /// a template's <see cref="PageTemplate{T}.JsonLd"/> and its component views' <see cref="ComponentView{T}.JsonLd"/> add.
    /// False for a site that writes its own.
    /// </summary>
    public bool StructuredData { get; set; } = true;

    /// <summary>
    /// <c>Cache-Control</c> of pages anyone may see, and of their redirects and 404s: a CDN keeps them until a publish
    /// purges them by tag. Shorten <c>s-maxage</c> where nothing purges the CDN.
    /// </summary>
    public string CacheControl { get; set; } = "public, max-age=0, s-maxage=31536000, stale-while-revalidate=60";

    /// <summary>
    /// What pages may load beyond the site itself, sent as their <c>Content-Security-Policy</c> (docs/spec/09-security.md#a-sites-pages):
    /// <c>new() { Scripts = ["https://plausible.io"] }</c>, or <c>new()</c> for nothing more. Null, the default, says who may frame a page
    /// and nothing about what it loads. A development host also allows what hot reload needs. A policy that the app sets on a response itself
    /// wins: it stands in place of this one.
    /// </summary>
    public ContentSecurity? ContentSecurity { get; set; }

    /// <summary>
    /// Who may show the site in a frame beside the site itself, a list of CSP sources: <c>["https://partner.example.com"]</c>. With or without
    /// <see cref="ContentSecurity"/>. The admin's preview pane needs nothing here. A <c>Content-Security-Policy</c> of the app's own that has a
    /// <c>frame-ancestors</c> wins.
    /// </summary>
    public IReadOnlyList<string> FrameAncestors { get; set; } = [];

    /// <summary>
    /// Whether preview's cookies are <c>Secure</c>, which a preview in the admin's pane on another origin needs (browsers
    /// take <c>http://localhost</c> as secure). False only for a development host on plain HTTP under another name.
    /// </summary>
    public bool SecurePreviewCookies { get; set; } = true;

    /// <summary>
    /// The most a page view may take (docs/spec/07-frontend.md#the-razor-front-end-m19): from the request to its answer,
    /// every read the page makes shares it (the site, what is at the path, and the template's, layout's and component
    /// views' own reads). When it runs out, the visitor gets the site's error page with status 503 and
    /// <c>Retry-After: 1</c>, and a read that starts after it fails at once with
    /// <see cref="Reading.PageTimeoutException"/>. Default ten seconds; <see cref="TimeSpan.Zero"/> turns it off; a
    /// value too large for a timer is capped. Preview's routes and stream, the sitemap, robots.txt and statistics
    /// aren't page views and aren't limited by it.
    /// </summary>
    public TimeSpan PageTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The culture a page renders in (docs/spec/07-frontend.md#words-the-site-writes): the request's <c>CurrentCulture</c> and
    /// <c>CurrentUICulture</c> while its template, layout and components render, so <c>IStringLocalizer</c> and <c>.resx</c> files
    /// speak the page's locale and numbers and dates are written its way. By default the culture named as the locale is
    /// (<see cref="CultureOf"/>); return another for a locale whose name isn't a culture's, or to write <c>en</c> as <c>en-GB</c>.
    /// Returning null leaves the culture as it is; setting this to null leaves it for every page.
    /// </summary>
    public Func<SiteRequest, CultureInfo?>? Culture { get; set; } = request => CultureOf(request.Locale);

    private static readonly ConcurrentDictionary<string, CultureInfo?> s_cultures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The culture .NET knows by a locale's name (<c>nb</c>, <c>en-GB</c>), or null when it knows none by that name, or the app
    /// runs with invariant globalization. The answers for the first names asked (a site's locales) are kept, so a locale that
    /// names no culture isn't looked up on every page.
    /// </summary>
    public static CultureInfo? CultureOf(string locale)
    {
        ArgumentNullException.ThrowIfNull(locale);
        if (s_cultures.TryGetValue(locale, out var known))
        {
            return known;
        }
        CultureInfo? culture;
        try
        {
            culture = CultureInfo.GetCultureInfo(locale, predefinedOnly: true);
            culture = culture.Equals(CultureInfo.InvariantCulture) ? null : culture;
        }
        catch (CultureNotFoundException)
        {
            culture = null;
        }
        if (s_cultures.Count < KeptCultures)
        {
            s_cultures.TryAdd(locale, culture);
        }
        return culture;
    }

    /// <summary>How many names <see cref="CultureOf"/> keeps the answer for: far more than a host has locales.</summary>
    private const int KeptCultures = 256;
}

/// <summary>Adds the Razor front end to a host.</summary>
public static class RazorSiteExtensions
{
    private const string NoNativeAot = "The Razor front end finds templates by reflection and doesn't run trimmed or as native AOT. Publish this host without PublishAot.";

    /// <summary>
    /// Renders the host's site with Razor components (docs/spec/07-frontend.md#the-razor-front-end-m19): the templates and
    /// component views in <typeparamref name="TApp"/>'s project, inside <typeparamref name="TApp"/>, the site's document.
    /// <c>MapAronia()</c> maps it behind every other endpoint of the app, so a page never hides one.
    /// </summary>
    [RequiresUnreferencedCode(NoNativeAot)]
    [RequiresDynamicCode(NoNativeAot)]
    public static AroniaBuilder AddRazorSite<TApp>(this AroniaBuilder builder, Action<RazorSiteOptions>? configure = null) where TApp : Microsoft.AspNetCore.Components.IComponent
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        if (services.Any(s => s.ServiceType == typeof(RazorSiteOptions)))
        {
            throw new InvalidOperationException("Aronia: a host renders its site with one App; AddRazorSite was called twice.");
        }
        var options = new RazorSiteOptions(typeof(TApp));
        configure?.Invoke(options);
        if (options.PageTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.PageTimeout), options.PageTimeout, "Aronia: PageTimeout is the most a page view may take; zero turns it off.");
        }
        if (options.ContentSecurity is { } allow)
        {
            // A source that isn't one fails the start, not the first page.
            SiteHeaders.Policy(allow, development: false);
        }
        SiteHeaders.Checked(options.FrameAncestors);
        services.AddSingleton(options);
        services.AddSingleton(new RenderedSite(options.Site));
        services.AddRazorComponents();
        // The default encoder writes every letter outside ASCII as a character reference (å as &#xE5;). The pages are UTF-8.
        services.AddSingleton(HtmlEncoder.Create(UnicodeRanges.All));
        services.AddSingleton<TemplateMap>();
        services.AddSingleton<SiteAssets>();
        services.AddSingleton<OtherMethods>();
        services.AddSingleton<SitePages>();
        services.AddSingleton(sp =>
        {
            var cache = new PageCacheOptions();
            sp.GetRequiredService<IConfiguration>().GetSection(PageCacheOptions.Section).Bind(cache);
            return cache;
        });
        services.AddSingleton<PageCache>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<PageCacheFollower>(sp, sp.GetRequiredService<IStorage>().EventLog));
        services.AddHostedService(sp => sp.GetRequiredService<PageCacheFollower>());
        services.AddSingleton<PageEndpoints>();
        services.AddScoped<SiteRequest>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, TemplateCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaEndpoints, SiteEndpoints>());
        return builder;
    }

    /// <summary>
    /// Registers an assembly of component views a package brings
    /// (docs/spec/07-frontend.md#templates-and-component-views): its views render the component types the site has no view
    /// for, and a view in the site for the same type replaces one from a package. A package's builder method calls this, so
    /// a site that installs the package does nothing.
    /// </summary>
    public static AroniaBuilder AddComponentViews(this AroniaBuilder builder, Assembly views)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(views);
        builder.Services.AddSingleton(new PackageViews(views));
        return builder;
    }
}

/// <summary>An assembly a package registered as holding component views.</summary>
internal sealed record PackageViews(Assembly Assembly);

/// <summary>
/// Component types the site renders without a component view of their own (inside another component's view, say), or page
/// types it has no pages for: <c>[assembly: WithoutView(typeof(Fact))]</c>. Nothing warns about them.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class WithoutViewAttribute(params Type[] types) : Attribute
{
    /// <summary>The model types.</summary>
    public IReadOnlyList<Type> Types { get; } = types;
}
