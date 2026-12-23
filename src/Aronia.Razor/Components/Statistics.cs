using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Http;

namespace Aronia.Razor;

/// <summary>
/// Counts a view of the page being rendered, or its address as missing on the not-found page (docs/spec/07-frontend.md#statistics):
/// <c>&lt;SiteStatistics /&gt;</c> once, at the end of <c>&lt;body&gt;</c> in the site's <c>App.razor</c>. The visitor's browser counts it, once
/// it shows the page. Renders nothing in a preview, on any other page, and on a host that counts nothing (without <c>AddStatistics()</c>).
/// </summary>
public sealed class SiteStatistics : ComponentBase
{
    /// <summary>The request the page is rendered for.</summary>
    [Inject]
    public SiteRequest Request { get; set; } = null!;

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var missing = Request.HttpContext.Response.StatusCode == StatusCodes.Status404NotFound;
        if (!Counts(Request) || !missing && Request is not { Page: not null, PageEndpoint: null })
        {
            return;
        }
        builder.OpenElement(0, "aronia-statistics");
        if (missing)
        {
            builder.AddAttribute(1, "missing", true);
        }
        else
        {
            builder.AddAttribute(2, "entry", Request.Page!.Page.Id.ToString());
            builder.AddAttribute(3, "locale", Request.Page.Page.Locale);
        }
        builder.CloseElement();
        builder.OpenComponent<StatisticsScript>(4);
        builder.CloseComponent();
    }

    internal static bool Counts(SiteRequest request) => request.Preview is null && StatisticsRoutes.Collector(request.HttpContext.RequestServices) is not null;
}

/// <summary>
/// Counts a search and the result opened from it (docs/spec/07-frontend.md#statistics): put it around the results of a page that shows
/// them, with <c>data-aronia-entry</c> and the entry's id on each result, or on something its link is in. Shows its content and counts
/// nothing in a preview and on a host that counts nothing.
/// </summary>
public sealed class SearchStatistics : ComponentBase
{
    /// <summary>The request the page is rendered for.</summary>
    [Inject]
    public SiteRequest Request { get; set; } = null!;

    /// <summary>What was searched for, as it was typed. Nothing is counted for an empty one.</summary>
    [Parameter, EditorRequired]
    public string? Term { get; set; }

    /// <summary>The locale searched in. Default: the request's.</summary>
    [Parameter]
    public string? Locale { get; set; }

    /// <summary>How many results there are, on every page of them.</summary>
    [Parameter, EditorRequired]
    public int Results { get; set; }

    /// <summary>The results.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (string.IsNullOrWhiteSpace(Term) || !SiteStatistics.Counts(Request))
        {
            builder.AddContent(0, ChildContent);
            return;
        }
        builder.OpenElement(1, "aronia-search");
        builder.AddAttribute(2, "term", Term);
        builder.AddAttribute(3, "locale", Locale ?? Request.Locale);
        builder.AddAttribute(4, "results", Results.ToString(CultureInfo.InvariantCulture));
        builder.AddContent(5, ChildContent);
        builder.CloseElement();
        builder.OpenComponent<StatisticsScript>(6);
        builder.CloseComponent();
    }
}

/// <summary>The script both components need; a browser runs it once, however often a page has it.</summary>
internal sealed class StatisticsScript : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenElement(0, "script");
        builder.AddAttribute(1, "type", "module");
        builder.AddAttribute(2, "src", StatisticsRoutes.Script.Url);
        // What the page shows comes first: a browser fetches a module as early as a stylesheet otherwise.
        builder.AddAttribute(3, "fetchpriority", "low");
        builder.CloseElement();
    }
}
