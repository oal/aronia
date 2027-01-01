using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Aronia.Content;

namespace Aronia.Razor;

/// <summary>
/// A rich-text field (docs/spec/07-frontend.md#rich-text): its blocks as HTML, its embedded components with their
/// <see cref="ComponentView{T}"/>, its internal links where they go now. Everything an editor wrote is encoded, and a link
/// whose URL isn't safe is its text. <see cref="Node"/> and <see cref="Mark"/> render a kind of block or mark another way.
/// </summary>
/// <remarks>The markup is <c>toHtml</c>'s in <c>@aronia-cms/richtext</c>; both run the documents in <c>tests/fixtures/richtext</c>.</remarks>
public sealed class RichTextView : ComponentBase
{
    [Inject]
    internal SiteRequest Request { get; set; } = null!;

    [Inject]
    internal TemplateMap Map { get; set; } = null!;

    [CascadingParameter]
    internal EditScope? Scope { get; set; }

    [CascadingParameter]
    internal JsonLdScope? JsonLdScope { get; set; }

    /// <summary>The field's value.</summary>
    [Parameter, EditorRequired]
    public RichText? Value { get; set; }

    /// <summary>The field the text is in, as <see cref="ComponentList.Field"/>, so the fields of its components can be edited on the page. The text itself needs no name.</summary>
    [Parameter]
    public string? Field { get; set; }

    /// <summary>Wraps the text in a <c>&lt;div&gt;</c> with this class; without it the blocks stand on their own.</summary>
    [Parameter]
    public string? Class { get; set; }

    /// <summary>
    /// Renders every block, nested ones too: <c>&lt;Node Context="node"&gt;@if (node.Type == "codeBlock") { &lt;Code Text="@node.PlainText" /&gt; } else { @node.Default }&lt;/Node&gt;</c>.
    /// Embedded components aren't blocks; their views render them.
    /// </summary>
    [Parameter]
    public RenderFragment<RichTextNode>? Node { get; set; }

    /// <summary>Renders every mark, as <see cref="Node"/> does blocks: a link that opens elsewhere, say.</summary>
    [Parameter]
    public RenderFragment<RichTextMark>? Mark { get; set; }

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (Value is not { IsEmpty: false } value)
        {
            return;
        }
        if (Class is null)
        {
            RenderBlocks(builder, value.Rendered);
            return;
        }
        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", Class);
        RenderBlocks(builder, value.Rendered);
        builder.CloseElement();
    }

    private static readonly string[] HeadingNames = ["h1", "h2", "h3", "h4", "h5", "h6"];

    /// <summary>
    /// Renders a block's children: directly from the JSON when no <see cref="Node"/> or <see cref="Mark"/> replaces the
    /// default rendering, so no <see cref="RichTextNode"/>, <see cref="RichTextMark"/> or fragment is made per block.
    /// </summary>
    private void RenderBlocks(RenderTreeBuilder builder, JsonObject parent)
    {
        if (parent["content"] is not JsonArray children)
        {
            return;
        }
        foreach (var item in children)
        {
            if (item is not JsonObject node)
            {
                continue;
            }
            builder.OpenRegion(2);
            if (Type(node) == "component")
            {
                Component(builder, node);
            }
            else if (Node is null && Mark is null)
            {
                RenderDefaultBlock(builder, node);
            }
            else
            {
                Block(builder, node);
            }
            builder.CloseRegion();
        }
    }

    private void RenderDefaultBlock(RenderTreeBuilder builder, JsonObject node)
    {
        switch (Type(node))
        {
            case "paragraph":
                builder.OpenElement(0, "p");
                RenderInlines(builder, node);
                builder.CloseElement();
                break;
            case "heading" when Number(node, "level") is >= 1 and <= 6 and var level:
                builder.OpenElement(0, HeadingNames[level - 1]);
                builder.AddAttribute(1, "id", Text(node, "id") is { Length: > 0 } id ? id : null);
                RenderInlines(builder, node);
                builder.CloseElement();
                break;
            case "bulletList":
                builder.OpenElement(0, "ul");
                RenderListItems(builder, node);
                builder.CloseElement();
                break;
            case "orderedList":
                builder.OpenElement(0, "ol");
                builder.AddAttribute(1, "start", Number(node, "start") is { } start and not 1 ? start.ToString(CultureInfo.InvariantCulture) : null);
                RenderListItems(builder, node);
                builder.CloseElement();
                break;
            case "blockquote":
                builder.OpenElement(0, "blockquote");
                RenderBlocks(builder, node);
                builder.CloseElement();
                break;
            case "codeBlock":
                builder.OpenElement(0, "pre");
                builder.OpenElement(1, "code");
                builder.AddAttribute(2, "class", Text(node, "language") is { Length: > 0 } language ? "language-" + language : null);
                builder.AddContent(3, RichTextNode.TextOf(node));
                builder.CloseElement();
                builder.CloseElement();
                break;
            case "horizontalRule":
                builder.OpenElement(0, "hr");
                builder.CloseElement();
                break;
            case "table":
                builder.OpenElement(0, "table");
                builder.OpenElement(1, "tbody");
                if (node["content"] is JsonArray rows)
                {
                    foreach (var rowItem in rows)
                    {
                        if (rowItem is not JsonObject row)
                        {
                            continue;
                        }
                        builder.OpenElement(0, "tr");
                        if (row["content"] is JsonArray cells)
                        {
                            foreach (var cellItem in cells)
                            {
                                if (cellItem is not JsonObject cell)
                                {
                                    continue;
                                }
                                builder.OpenElement(1, Type(cell) == "tableHeader" ? "th" : "td");
                                builder.AddAttribute(2, "colspan", Span(cell, "colspan"));
                                builder.AddAttribute(3, "rowspan", Span(cell, "rowspan"));
                                RenderBlocks(builder, cell);
                                builder.CloseElement();
                            }
                        }
                        builder.CloseElement();
                    }
                }
                builder.CloseElement();
                builder.CloseElement();
                break;
        }
    }

    private void RenderListItems(RenderTreeBuilder builder, JsonObject list)
    {
        if (list["content"] is not JsonArray items)
        {
            return;
        }
        foreach (var item in items)
        {
            if (item is not JsonObject entry)
            {
                continue;
            }
            builder.OpenElement(0, "li");
            RenderBlocks(builder, entry);
            builder.CloseElement();
        }
    }

    private void RenderInlines(RenderTreeBuilder builder, JsonObject parent)
    {
        if (parent["content"] is not JsonArray children)
        {
            return;
        }
        foreach (var item in children)
        {
            if (item is not JsonObject node)
            {
                continue;
            }
            builder.OpenRegion(0);
            if (Type(node) == "hardBreak")
            {
                builder.OpenElement(0, "br");
                builder.CloseElement();
            }
            else
            {
                RenderDefaultMarks(builder, node, 0);
            }
            builder.CloseRegion();
        }
    }

    private void RenderDefaultMarks(RenderTreeBuilder builder, JsonObject node, int start)
    {
        if (node["marks"] is not JsonArray marks || start >= marks.Count)
        {
            builder.AddContent(0, (string?)node["text"]);
            return;
        }
        var index = start;
        while (index < marks.Count && marks[index] is not JsonObject)
        {
            index++;
        }
        if (index == marks.Count)
        {
            builder.AddContent(0, (string?)node["text"]);
            return;
        }
        var json = (JsonObject)marks[index]!;
        var name = MarkName(json);
        if (name is null)
        {
            RenderDefaultMarks(builder, node, index + 1);
            return;
        }
        builder.OpenElement(0, name);
        if (name == "a")
        {
            builder.AddAttribute(1, "href", Href(json));
            if (json["attrs"] is JsonObject attrs && attrs["newTab"] is JsonValue flag && flag.TryGetValue<bool>(out var newTab) && newTab)
            {
                builder.AddAttribute(2, "target", "_blank");
                builder.AddAttribute(3, "rel", "noopener");
            }
            builder.AddAttribute(4, "title", Text(json, "title") is { Length: > 0 } title ? title : null);
        }
        RenderDefaultMarks(builder, node, index + 1);
        builder.CloseElement();
    }

    private string? MarkName(JsonObject mark) => Type(mark) switch
    {
        "bold" => "strong",
        "italic" => "em",
        "underline" => "u",
        "strike" => "s",
        "code" => "code",
        "subscript" => "sub",
        "superscript" => "sup",
        "link" when Href(mark) is not null => "a",
        _ => null,
    };

    private static string? Text(JsonObject node, string name) =>
        (node["attrs"] as JsonObject)?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Number(JsonObject node, string name) =>
        (node["attrs"] as JsonObject)?[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private RenderFragment Blocks(JsonObject parent) => builder =>
    {
        foreach (var node in Children(parent))
        {
            builder.OpenRegion(2);
            if (Type(node) == "component")
            {
                Component(builder, node);
            }
            else
            {
                Block(builder, node);
            }
            builder.CloseRegion();
        }
    };

    private void Component(RenderTreeBuilder builder, JsonObject node)
    {
        if (node["attrs"] is JsonObject attrs && (string?)attrs["componentType"] is { } type && attrs["fields"] is JsonObject fields)
        {
            var key = (string?)attrs["key"];
            var shared = (string?)attrs["sys"]?["ref"] is { } id && Guid.TryParse(id, out var entry) ? entry : (Guid?)null;
            ViewOf.Render(builder, Map, Value!.ReadComponent(type, fields), key, ViewOf.ScopeOf(Scope, Field, key, shared, (string?)attrs["sys"]?["locale"]), JsonLdScope ?? Request.JsonLdRoot);
        }
    }

    private void Block(RenderTreeBuilder builder, JsonObject json)
    {
        var node = new RichTextNode(json, Content(json));
        node.Default = inner => Default(inner, node);
        if (Node is null)
        {
            node.Default(builder);
        }
        else
        {
            builder.AddContent(0, Node, node);
        }
    }

    private static void Default(RenderTreeBuilder builder, RichTextNode node)
    {
        switch (node.Type)
        {
            case "paragraph":
                Element("p");
                break;
            case "heading" when node.Level is >= 1 and <= 6:
                builder.OpenElement(0, string.Create(CultureInfo.InvariantCulture, $"h{node.Level}"));
                builder.AddAttribute(1, "id", string.IsNullOrEmpty(node.Id) ? null : node.Id);
                builder.AddContent(2, node.Content);
                builder.CloseElement();
                break;
            case "bulletList":
                Element("ul");
                break;
            case "orderedList":
                builder.OpenElement(0, "ol");
                builder.AddAttribute(1, "start", node.Start is { } start and not 1 ? start.ToString(CultureInfo.InvariantCulture) : null);
                builder.AddContent(2, node.Content);
                builder.CloseElement();
                break;
            case "blockquote":
                Element("blockquote");
                break;
            case "codeBlock":
                builder.OpenElement(0, "pre");
                builder.OpenElement(1, "code");
                builder.AddAttribute(2, "class", string.IsNullOrEmpty(node.Language) ? null : "language-" + node.Language);
                builder.AddContent(3, node.Content);
                builder.CloseElement();
                builder.CloseElement();
                break;
            case "horizontalRule":
                builder.OpenElement(0, "hr");
                builder.CloseElement();
                break;
            case "table":
                builder.OpenElement(0, "table");
                builder.OpenElement(1, "tbody");
                builder.AddContent(2, node.Content);
                builder.CloseElement();
                builder.CloseElement();
                break;
        }

        void Element(string name)
        {
            builder.OpenElement(0, name);
            builder.AddContent(1, node.Content);
            builder.CloseElement();
        }
    }

    /// <summary>What is inside a block's element: text, list items, table rows, or more blocks.</summary>
    private RenderFragment Content(JsonObject node) => Type(node) switch
    {
        "paragraph" or "heading" => Inlines(node),
        "codeBlock" => builder => builder.AddContent(0, RichTextNode.TextOf(node)),
        "bulletList" or "orderedList" => builder =>
        {
            foreach (var item in Children(node))
            {
                builder.OpenElement(0, "li");
                builder.AddContent(1, Blocks(item));
                builder.CloseElement();
            }
        },
        "table" => builder =>
        {
            foreach (var row in Children(node))
            {
                builder.OpenElement(0, "tr");
                foreach (var cell in Children(row))
                {
                    builder.OpenElement(1, Type(cell) == "tableHeader" ? "th" : "td");
                    builder.AddAttribute(2, "colspan", Span(cell, "colspan"));
                    builder.AddAttribute(3, "rowspan", Span(cell, "rowspan"));
                    builder.AddContent(4, Blocks(cell));
                    builder.CloseElement();
                }
                builder.CloseElement();
            }
        },
        _ => Blocks(node),
    };

    private static string? Span(JsonObject cell, string name) =>
        (cell["attrs"] as JsonObject)?[name] is JsonValue value && value.TryGetValue<int>(out var span) && span != 1 ? span.ToString(CultureInfo.InvariantCulture) : null;

    private RenderFragment Inlines(JsonObject parent) => builder =>
    {
        foreach (var node in Children(parent))
        {
            builder.OpenRegion(0);
            if (Type(node) == "hardBreak")
            {
                builder.OpenElement(0, "br");
                builder.CloseElement();
            }
            else
            {
                var text = (string?)node["text"];
                // The first mark is the outermost element.
                RenderFragment content = inner => inner.AddContent(0, text);
                foreach (var mark in (node["marks"] as JsonArray)?.OfType<JsonObject>().Reverse() ?? [])
                {
                    content = Marked(mark, content);
                }
                content(builder);
            }
            builder.CloseRegion();
        }
    };

    private RenderFragment Marked(JsonObject json, RenderFragment content)
    {
        var mark = new RichTextMark(json, Href(json), content);
        mark.Default = builder => Default(builder, mark);
        return Mark is null ? mark.Default : Mark(mark);
    }

    private static void Default(RenderTreeBuilder builder, RichTextMark mark)
    {
        var name = mark.Type switch
        {
            "bold" => "strong",
            "italic" => "em",
            "underline" => "u",
            "strike" => "s",
            "code" => "code",
            "subscript" => "sub",
            "superscript" => "sup",
            "link" when mark.Href is not null => "a",
            _ => null,
        };
        if (name is null)
        {
            mark.Content(builder);
            return;
        }
        builder.OpenElement(0, name);
        if (name == "a")
        {
            builder.AddAttribute(1, "href", mark.Href);
            if (mark.NewTab)
            {
                builder.AddAttribute(2, "target", "_blank");
                builder.AddAttribute(3, "rel", "noopener");
            }
            builder.AddAttribute(4, "title", string.IsNullOrEmpty(mark.Title) ? null : mark.Title);
        }
        builder.AddContent(5, mark.Content);
        builder.CloseElement();
    }

    /// <summary>Where a link goes: an internal one's current URL with its query and anchor (on its locale's origin, with a host per locale), an external one's own, when it is safe.</summary>
    private string? Href(JsonObject mark)
    {
        if (Type(mark) != "link" || mark["attrs"] is not JsonObject attrs)
        {
            return null;
        }
        if ((string?)attrs["kind"] != "internal")
        {
            var href = (string?)attrs["href"];
            return href is null || !Markdown.IsSafeHref(href) ? null : href;
        }
        var target = (attrs["ref"] as JsonObject)?["sys"] as JsonObject;
        var url = attrs.TryGetPropertyValue("url", out var explicitUrl)
            ? explicitUrl is JsonValue value && value.TryGetValue<string>(out var text) ? text : null
            : (string?)target?["url"];
        return url is null || !Markdown.IsSafeHref(url) ? null : Request.UrlOf(url, (string?)target?["locale"]);
    }

    private static string? Type(JsonObject node) => (string?)node["type"];

    private static IEnumerable<JsonObject> Children(JsonObject node) => (node["content"] as JsonArray)?.OfType<JsonObject>() ?? [];
}

/// <summary>A block of a rich text, for <see cref="RichTextView.Node"/>.</summary>
public sealed class RichTextNode
{
    private readonly JsonObject _json;

    internal RichTextNode(JsonObject json, RenderFragment content)
    {
        _json = json;
        Content = content;
    }

    /// <summary>The block's type: <c>paragraph</c>, <c>heading</c>, <c>bulletList</c>, <c>orderedList</c>, <c>blockquote</c>, <c>codeBlock</c>, <c>horizontalRule</c> or <c>table</c>.</summary>
    public string Type => (string?)_json["type"] ?? "";

    /// <summary>A heading's level, 1 to 6.</summary>
    public int? Level => Number("level");

    /// <summary>A heading's id, to link to.</summary>
    public string? Id => Text("id");

    /// <summary>A code block's language.</summary>
    public string? Language => Text("language");

    /// <summary>An ordered list's first number, when it isn't 1.</summary>
    public int? Start => Number("start");

    /// <summary>The block's text without its markup: a code block's code, for a highlighter.</summary>
    public string PlainText => Stega.Clean(TextOf(_json));

    /// <summary>What is inside the block's element, rendered.</summary>
    public RenderFragment Content { get; }

    /// <summary>The block as it renders without an override.</summary>
    public RenderFragment Default { get; internal set; } = null!;

    internal static string TextOf(JsonObject node) =>
        (string?)node["text"] ?? string.Concat((node["content"] as JsonArray)?.OfType<JsonObject>().Select(TextOf) ?? []);

    private string? Text(string name) => (_json["attrs"] as JsonObject)?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private int? Number(string name) => (_json["attrs"] as JsonObject)?[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}

/// <summary>A mark on a piece of rich text, for <see cref="RichTextView.Mark"/>.</summary>
public sealed class RichTextMark
{
    internal RichTextMark(JsonObject json, string? href, RenderFragment content)
    {
        Type = (string?)json["type"] ?? "";
        Title = (json["attrs"] as JsonObject)?["title"] is JsonValue value && value.TryGetValue<string>(out var title) ? title : null;
        NewTab = (json["attrs"] as JsonObject)?["newTab"] is JsonValue flag && flag.TryGetValue<bool>(out var newTab) && newTab;
        Href = href;
        Content = content;
    }

    /// <summary>The mark's type: <c>bold</c>, <c>italic</c>, <c>underline</c>, <c>strike</c>, <c>code</c>, <c>subscript</c>, <c>superscript</c> or <c>link</c>.</summary>
    public string Type { get; }

    /// <summary>Where a link goes now; null when its target has no page or its URL isn't safe, which renders as text.</summary>
    public string? Href { get; }

    /// <summary>A link's title.</summary>
    public string? Title { get; }

    /// <summary>Whether a link opens in a new tab (<c>target="_blank" rel="noopener"</c>).</summary>
    public bool NewTab { get; }

    /// <summary>What the mark is on, rendered.</summary>
    public RenderFragment Content { get; }

    /// <summary>The mark as it renders without an override.</summary>
    public RenderFragment Default { get; internal set; } = null!;
}
