using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Aronia.Content;
using Aronia.Reading;

namespace Aronia.Razor;

/// <summary>
/// The entry (and where in it) that fields are addressed in for editing on the page: the page's entry, then each
/// embedded component's place in it; a shared component's own entry, from its root.
/// </summary>
internal sealed record EditScope(Guid Entry, string Locale, string Prefix, JsonObject? Hints = null)
{
    public EditScope Inside(string field, string? key) => this with { Prefix = $"{Prefix}{TemplateNames.Field(field)}{(key is null ? "" : $"[k:{key}]")}." };

    public string Address(string path) => Stega.Address(Entry, Locale, Prefix + path);
}

internal static class TemplateNames
{
    /// <summary>A field's key: its property's name in camelCase, the manifest's rule (a key comes back as it is).</summary>
    public static string Field(string property) => JsonNamingPolicy.CamelCase.ConvertName(property);

    /// <summary>The path of <c>a => a.Seo.Title</c>: <c>seo.title</c>.</summary>
    public static string PathOf(LambdaExpression field)
    {
        var names = new Stack<string>();
        var at = field.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : field.Body;
        while (at is MemberExpression member)
        {
            names.Push(Field(member.Member.Name));
            at = member.Expression;
        }
        return at is ParameterExpression && names.Count > 0 ? string.Join('.', names)
            : throw new ArgumentException($"'{field}' doesn't name a field: write it as a => a.Heading, or a => a.Seo.Title for one in a plain object.", nameof(field));
    }
}

/// <summary>
/// A place in the page's component tree for structured data: the nodes of the view at this place and the places of the
/// views rendered inside it. In order, a view's own nodes come first, then its nested views' in render order, then its
/// next sibling's: the order the views appear in the document. A view that isn't rendered has no place.
/// </summary>
internal sealed class JsonLdScope
{
    private readonly JsonLdScope? _parent;
    private readonly List<JsonLdScope> _children = [];
    private Func<JsonLdContext, IEnumerable<JsonObject?>>? _jsonLd;

    public JsonLdScope(JsonLdScope? parent) => _parent = parent;

    /// <summary>Whether a view has recorded its nodes here.</summary>
    public bool Provided => _jsonLd is not null;

    /// <summary>Records the view's nodes and puts this place in its parent, in the order views render.</summary>
    public void Provide(Func<JsonLdContext, IEnumerable<JsonObject?>> jsonLd)
    {
        if (_jsonLd is not null)
        {
            throw new InvalidOperationException("This structured data scope already has a view.");
        }
        _jsonLd = jsonLd;
        _parent?._children.Add(this);
    }

    /// <summary>Every view's nodes from here down, in document order.</summary>
    public IEnumerable<Func<JsonLdContext, IEnumerable<JsonObject?>>> InOrder()
    {
        if (_jsonLd is not null)
        {
            yield return _jsonLd;
        }
        foreach (var child in _children)
        {
            foreach (var jsonLd in child.InOrder())
            {
                yield return jsonLd;
            }
        }
    }
}

/// <summary>
/// A Razor component of the site: what the page being rendered is, and how to read and link. Templates and component views
/// inherit it; any other component of the site can (<c>@inherits SiteComponent</c>).
/// </summary>
public abstract class SiteComponent : ComponentBase
{
    /// <summary>The request the page is rendered for.</summary>
    [Inject]
    public SiteRequest Request { get; set; } = null!;

    [CascadingParameter]
    internal EditScope? Scope { get; set; }

    [CascadingParameter]
    internal JsonLdScope? JsonLdScope { get; set; }

    /// <summary>Reads the site: <c>Site.Query&lt;Article&gt;()</c>, <c>Site.SingletonAsync&lt;Menu&gt;("main")</c>.</summary>
    protected SiteReader Site => Request.Site;

    /// <summary>The page at the request's path, with what the system knows about it (its id, title, URL, breadcrumbs); null on a not-found or error page.</summary>
    protected ResolvedPage? Page => Request.Page;

    /// <summary>
    /// Limits how long any shared cache may keep the page this component is on:
    /// <c>protected override void OnInitialized() => CacheAtMost(TimeSpan.FromMinutes(5));</c>.
    /// The rules are <see cref="SiteRequest.CacheAtMost"/>'s.
    /// </summary>
    protected void CacheAtMost(TimeSpan limit) => Request.CacheAtMost(limit, GetType().Name);

    /// <inheritdoc cref="SiteRequest.UrlOf{T}(Ref{T})"/>
    protected string? UrlOf<T>(Ref<T>? target) where T : IEntry => Request.UrlOf(target);

    /// <inheritdoc cref="SiteRequest.UrlOf(Link)"/>
    protected string? UrlOf(Link? link) => Request.UrlOf(link);

    /// <inheritdoc cref="SiteRequest.UrlOf{T}(EntryRead{T})"/>
    protected string? UrlOf<T>(EntryRead<T>? entry) where T : class => Request.UrlOf(entry);

    /// <inheritdoc cref="SiteRequest.UrlOf(Breadcrumb)"/>
    protected string? UrlOf(Breadcrumb? crumb) => Request.UrlOf(crumb);

    /// <inheritdoc cref="SiteRequest.ShareImageOf"/>
    protected ShareImage? ShareImageOf(IAssetReference? source, string? preset = null) => Request.ShareImageOf(source, preset);

    /// <summary>
    /// The attributes that make an element open a field of an entry that was read (a listing's item, a singleton) in the
    /// admin's preview pane: <c>&lt;h2 @attributes="Edit(item, a => a.Heading)"&gt;</c>. Null outside a preview.
    /// </summary>
    protected IReadOnlyDictionary<string, object>? Edit<T>(EntryRead<T> entry, Expression<Func<T, object?>> field) where T : class
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Request.Preview is null ? null : Attributes(Stega.Address(entry.Id, entry.Locale, TemplateNames.PathOf(field)));
    }

    private protected IReadOnlyDictionary<string, object>? EditHere(LambdaExpression field) =>
        Request.Preview is null || Scope is not { } scope ? null : Attributes(scope.Address(TemplateNames.PathOf(field)));

    /// <summary>
    /// The placeholder hint of a field of an entry read in a listing: <c>@Hint(article, a =&gt; a.Heading)</c>. Null outside
    /// a preview or when the entry's read has no hint for it.
    /// </summary>
    protected RenderFragment? Hint<T>(EntryRead<T> entry, Expression<Func<T, object?>> field) where T : class
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Request.Preview is null ? null : HintNode(entry.Document["sys"]?["hints"] as JsonObject, entry.Id, entry.Locale, "", field);
    }

    private protected RenderFragment? HintHere(LambdaExpression field) =>
        Request.Preview is null || Scope is not { } scope ? null : HintNode(scope.Hints, scope.Entry, scope.Locale, scope.Prefix, field);

    private static RenderFragment? HintNode(JsonObject? hints, Guid entry, string locale, string prefix, LambdaExpression field)
    {
        var path = TemplateNames.PathOf(field);
        if (hints?[$"{entry}:{prefix}{path}"] is not JsonObject hint || (string?)hint["kind"] is not { Length: > 0 } kind ||
            (string?)hint["label"] is not { } label || (string?)hint["placeholder"] is not { Length: > 0 } placeholder)
        {
            return null;
        }
        var address = Stega.Address(entry, locale, prefix + path);
        return builder =>
        {
            builder.OpenElement(0, "span");
            builder.AddAttribute(1, "class", "aronia-hint");
            builder.AddAttribute(2, "data-aronia", address);
            builder.AddAttribute(3, "data-aronia-hint", "");
            builder.AddAttribute(4, "data-kind", kind);
            builder.AddAttribute(5, "role", "note");
            builder.AddAttribute(6, "aria-label", $"{label}: {placeholder}");
            builder.AddContent(7, placeholder);
            builder.CloseElement();
        };
    }

    private static Dictionary<string, object> Attributes(string address) => new(StringComparer.Ordinal) { ["data-aronia"] = address };
}

/// <summary>
/// Renders the pages of a type: a Razor component with <c>@inherits PageTemplate&lt;Article&gt;</c> is found by that alone.
/// <typeparamref name="T"/> may be an interface (<see cref="IPage"/> for every page type without a template of its own).
/// References it reads whole are named with <see cref="IncludeAttribute"/>; a layout with <c>@layout</c>, as in any Razor component.
/// </summary>
/// <typeparam name="T">A routable content type of the model, or an interface page types have.</typeparam>
public abstract class PageTemplate<T> : SiteComponent where T : class
{
    /// <summary>The page's entry. Its references, images and links carry what was read.</summary>
    [Parameter]
    public T Entry { get; set; } = null!;

    /// <summary>The attributes that make an element open a field in the admin's preview pane: <c>&lt;h1 @attributes="Edit(a => a.Heading)"&gt;</c>. Null outside a preview.</summary>
    protected IReadOnlyDictionary<string, object>? Edit(Expression<Func<T, object?>> field) => EditHere(field);

    /// <summary>The placeholder hint of an empty field in preview: <c>@Hint(a =&gt; a.Heading)</c>. Null outside a preview or without one.</summary>
    protected RenderFragment? Hint(Expression<Func<T, object?>> field) => HintHere(field);

    /// <summary>
    /// What the page is about, for search engines (docs/spec/07-frontend.md#structured-data): schema.org nodes with a
    /// <c>@type</c>, the main one first. Only what the page shows belongs in it. Null and empty values are left out, so optional
    /// fields need no conditions. It is asked once, when the page has finished rendering.
    /// </summary>
    protected virtual IEnumerable<JsonObject?> JsonLd(JsonLdContext context) => [];

    /// <inheritdoc/>
    public override Task SetParametersAsync(ParameterView parameters)
    {
        Request.JsonLd = JsonLd;
        return base.SetParametersAsync(parameters);
    }
}

/// <summary>
/// Renders the components of a type wherever <see cref="ComponentList"/>, <see cref="ComponentItem"/> or
/// <see cref="RichTextView"/> finds one: a Razor component with <c>@inherits ComponentView&lt;Hero&gt;</c> is found by that alone.
/// </summary>
/// <typeparam name="T">A component type of the model, or an interface several have.</typeparam>
public abstract class ComponentView<T> : SiteComponent where T : IComponent
{
    /// <summary>The component's fields.</summary>
    [Parameter]
    public T Value { get; set; } = default!;

    /// <summary>The component's key, the same for its whole life: for an <c>id</c> to link to.</summary>
    [Parameter]
    public string? Key { get; set; }

    /// <summary>
    /// The attributes that make an element open a field in the admin's preview pane. Null outside a preview. A shared
    /// component's fields are addressed in its own entry (<c>{id}:{locale}:headline</c>), which the admin opens.
    /// </summary>
    protected IReadOnlyDictionary<string, object>? Edit(Expression<Func<T, object?>> field) => EditHere(field);

    /// <summary>The placeholder hint of an empty field in preview: <c>@Hint(b =&gt; b.Text)</c>. Null outside a preview or without one.</summary>
    protected RenderFragment? Hint(Expression<Func<T, object?>> field) => HintHere(field);

    private bool _registered;

    /// <summary>
    /// What this component adds to the page's structured data (docs/spec/07-frontend.md#structured-data): schema.org nodes
    /// with a <c>@type</c>, only what the component shows. They come after the template's nodes and never become what the
    /// page is about, in document order: the view's own nodes, then its nested components' in rendered order, then its
    /// next sibling's. Null and empty values are left out, so optional fields need no conditions. It is asked once, when
    /// the page has finished rendering.
    /// </summary>
    protected virtual IEnumerable<JsonObject?> JsonLd(JsonLdContext context) => [];

    /// <inheritdoc/>
    public override Task SetParametersAsync(ParameterView parameters)
    {
        if (!_registered)
        {
            _registered = true;
            // ViewOf.Render gives a view its own, unprovided scope. A view rendered directly inside another
            // ComponentView inherits the parent's already-provided scope instead, so it needs a child of it.
            var parent = parameters.TryGetValue<JsonLdScope?>(nameof(JsonLdScope), out var cascaded) ? cascaded : null;
            var scope = parent is { Provided: false } ? parent : new JsonLdScope(parent ?? Request.JsonLdRoot);
            scope.Provide(JsonLd);
        }
        return base.SetParametersAsync(parameters);
    }
}

/// <summary>The site's 404 page: a Razor component with <c>@inherits NotFoundTemplate</c>. Without one, visitors get a plain line of text.</summary>
public abstract class NotFoundTemplate : SiteComponent
{
    /// <summary>Whether something was published at the path once.</summary>
    [Parameter]
    public bool Gone { get; set; }
}

/// <summary>
/// The site's error page, outside development: a Razor component with <c>@inherits ErrorTemplate</c>. Keep it simple: when it
/// fails too, visitors get a plain line of text.
/// </summary>
public abstract class ErrorTemplate : SiteComponent
{
    /// <summary>The request's trace identifier, which the host's log has too.</summary>
    [Parameter]
    public string TraceId { get; set; } = "";
}
