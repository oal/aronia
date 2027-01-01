using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Json;

namespace Aronia.Razor;

/// <summary>
/// Writes a rich text's blocks as HTML text, for a <see cref="RichTextView"/> without overrides: what its elements render as, made
/// from the document's text without a dictionary per node, a frame per element or a string per attribute.
/// </summary>
internal sealed class RichTextHtml : IDisposable
{
    private static readonly JsonWriterOptions Writing = new() { SkipValidation = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly HtmlEncoder _encoder;
    private readonly SiteRequest _request;
    private readonly QueryEndpoints.PooledBufferWriter _json = new(16 * 1024);
    private readonly QueryEndpoints.PooledBufferWriter _html = new(4 * 1024);
    private readonly JsonDocument _document;

    public RichTextHtml(JsonObject document, HtmlEncoder encoder, SiteRequest request)
    {
        _encoder = encoder;
        _request = request;
        using (var writer = new Utf8JsonWriter(_json, Writing))
        {
            document.WriteTo(writer);
        }
        _document = JsonDocument.Parse(_json.WrittenMemory, StoredJson.Options);
    }

    /// <summary>The document's blocks.</summary>
    public JsonElement.ArrayEnumerator Blocks => Children(_document.RootElement);

    public static string? Type(JsonElement node) => node.TryGetProperty("type", out var type) ? type.GetString() : null;

    /// <summary>A block as HTML; null when a component is somewhere inside it, which only a view renders.</summary>
    public string? Write(JsonElement block)
    {
        _html.Clear();
        return Block(block) ? Encoding.UTF8.GetString(_html.WrittenMemory.Span) : null;
    }

    public void Dispose()
    {
        _document.Dispose();
        _json.Dispose();
        _html.Dispose();
    }

    private bool Block(JsonElement node)
    {
        switch (Type(node))
        {
            case "component":
                return false;
            case "paragraph":
                Raw("<p>"u8);
                Inlines(node);
                Raw("</p>"u8);
                return true;
            case "heading" when Number(node, "level") is >= 1 and <= 6 and var level:
                var digit = (byte)('0' + level);
                Raw([(byte)'<', (byte)'h', digit]);
                Attribute(" id=\""u8, Attr(node, "id"));
                Raw(">"u8);
                Inlines(node);
                Raw([(byte)'<', (byte)'/', (byte)'h', digit, (byte)'>']);
                return true;
            case "bulletList":
                return Inside(node, "<ul>"u8, "</ul>"u8, "<li>"u8, "</li>"u8);
            case "orderedList":
                Raw("<ol"u8);
                Number(" start=\""u8, Number(node, "start"));
                return Inside(node, ">"u8, "</ol>"u8, "<li>"u8, "</li>"u8);
            case "blockquote":
                Raw("<blockquote>"u8);
                if (!Nested(node))
                {
                    return false;
                }
                Raw("</blockquote>"u8);
                return true;
            case "codeBlock":
                Raw("<pre><code"u8);
                Attribute(" class=\"language-"u8, Attr(node, "language"));
                Raw(">"u8);
                TextOf(node);
                Raw("</code></pre>"u8);
                return true;
            case "horizontalRule":
                Raw("<hr />"u8);
                return true;
            case "table":
                Raw("<table><tbody>"u8);
                foreach (var row in Children(node))
                {
                    if (row.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    Raw("<tr>"u8);
                    foreach (var cell in Children(row))
                    {
                        if (cell.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }
                        var header = Type(cell) == "tableHeader";
                        Raw(header ? "<th"u8 : "<td"u8);
                        Number(" colspan=\""u8, Number(cell, "colspan"));
                        Number(" rowspan=\""u8, Number(cell, "rowspan"));
                        Raw(">"u8);
                        if (!Nested(cell))
                        {
                            return false;
                        }
                        Raw(header ? "</th>"u8 : "</td>"u8);
                    }
                    Raw("</tr>"u8);
                }
                Raw("</tbody></table>"u8);
                return true;
            default:
                return true;
        }
    }

    /// <summary>An element with an element for each child, which holds blocks.</summary>
    private bool Inside(JsonElement node, ReadOnlySpan<byte> open, ReadOnlySpan<byte> close, ReadOnlySpan<byte> openItem, ReadOnlySpan<byte> closeItem)
    {
        Raw(open);
        foreach (var item in Children(node))
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            Raw(openItem);
            if (!Nested(item))
            {
                return false;
            }
            Raw(closeItem);
        }
        Raw(close);
        return true;
    }

    private bool Nested(JsonElement parent)
    {
        foreach (var block in Children(parent))
        {
            if (block.ValueKind == JsonValueKind.Object && !Block(block))
            {
                return false;
            }
        }
        return true;
    }

    private void Inlines(JsonElement parent)
    {
        foreach (var node in Children(parent))
        {
            if (node.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            if (Type(node) == "hardBreak")
            {
                Raw("<br />"u8);
            }
            else if (node.TryGetProperty("marks", out var marks) && marks.ValueKind == JsonValueKind.Array)
            {
                Marked(node, marks.EnumerateArray());
            }
            else
            {
                Text(Member(node, "text"));
            }
        }
    }

    /// <summary>A text in its marks' elements: the first mark is the outermost.</summary>
    private void Marked(JsonElement node, JsonElement.ArrayEnumerator marks)
    {
        if (!marks.MoveNext())
        {
            Text(Member(node, "text"));
            return;
        }
        var mark = marks.Current;
        var type = mark.ValueKind == JsonValueKind.Object ? Type(mark) : null;
        if (type == "link")
        {
            if (Href(mark) is not { } href)
            {
                Marked(node, marks);
                return;
            }
            Raw("<a href=\""u8);
            Text(href);
            Raw("\""u8);
            if (Attr(mark, "newTab").ValueKind == JsonValueKind.True)
            {
                Raw(" target=\"_blank\" rel=\"noopener\""u8);
            }
            Attribute(" title=\""u8, Attr(mark, "title"));
            Raw(">"u8);
            Marked(node, marks);
            Raw("</a>"u8);
            return;
        }
        var name = type switch
        {
            "bold" => "strong"u8,
            "italic" => "em"u8,
            "underline" => "u"u8,
            "strike" => "s"u8,
            "code" => "code"u8,
            "subscript" => "sub"u8,
            "superscript" => "sup"u8,
            _ => default,
        };
        if (name.IsEmpty)
        {
            Marked(node, marks);
            return;
        }
        Raw("<"u8);
        Raw(name);
        Raw(">"u8);
        Marked(node, marks);
        Raw("</"u8);
        Raw(name);
        Raw(">"u8);
    }

    private string? Href(JsonElement mark)
    {
        if (!mark.TryGetProperty("attrs", out var attrs) || attrs.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (Member(attrs, "kind").GetString() != "internal")
        {
            return RichTextView.LinkTo(_request, Member(attrs, "href").GetString(), null, external: true);
        }
        var target = Member(Member(attrs, "ref"), "sys");
        var url = attrs.TryGetProperty("url", out var given) ? given.ValueKind == JsonValueKind.String ? given.GetString() : null : Member(target, "url").GetString();
        return RichTextView.LinkTo(_request, url, Member(target, "locale").GetString(), external: false);
    }

    /// <summary>A node's text; a code block's is its nodes', one after the other.</summary>
    private void TextOf(JsonElement node)
    {
        if (Member(node, "text") is { ValueKind: not JsonValueKind.Null } text)
        {
            Text(text);
            return;
        }
        foreach (var child in Children(node))
        {
            if (child.ValueKind == JsonValueKind.Object)
            {
                TextOf(child);
            }
        }
    }

    private static readonly JsonElement Null = JsonElement.Parse("null");

    /// <summary>An object's member, or JSON's null for one that isn't there.</summary>
    private static JsonElement Member(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : Null;

    private static JsonElement Attr(JsonElement node, string name) => Member(Member(node, "attrs"), name);

    private static int? Number(JsonElement node, string name) =>
        Attr(node, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static JsonElement.ArrayEnumerator Children(JsonElement node) =>
        Member(node, "content") is { ValueKind: JsonValueKind.Array } content ? content.EnumerateArray() : default;

    private void Raw(ReadOnlySpan<byte> html)
    {
        html.CopyTo(_html.GetSpan(html.Length));
        _html.Advance(html.Length);
    }

    /// <summary>An attribute with a text, when there is one; <paramref name="open"/> is all before its value.</summary>
    private void Attribute(ReadOnlySpan<byte> open, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && !value.ValueEquals(""u8))
        {
            Raw(open);
            Text(value);
            Raw("\""u8);
        }
    }

    /// <summary>An attribute with a number, left out for 1, its default.</summary>
    private void Number(ReadOnlySpan<byte> open, int? number)
    {
        if (number is { } value and not 1)
        {
            Raw(open);
            Text(value.ToString(CultureInfo.InvariantCulture));
            Raw("\""u8);
        }
    }

    /// <summary>A JSON string's text; null has none, and anything else is refused as it is when read as a string.</summary>
    private void Text(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && JsonMarshal.GetRawUtf8Value(value)[1..^1] is var raw && !raw.Contains((byte)'\\'))
        {
            Encode(raw);
        }
        else if (value.GetString() is { } text)
        {
            Text(text);
        }
    }

    private void Text(string text)
    {
        var bytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        var rented = ArrayPool<byte>.Shared.Rent(bytes);
        Encode(rented.AsSpan(0, Encoding.UTF8.GetBytes(text, rented)));
        ArrayPool<byte>.Shared.Return(rented);
    }

    private void Encode(ReadOnlySpan<byte> text)
    {
        while (!text.IsEmpty)
        {
            _encoder.EncodeUtf8(text, _html.GetSpan(text.Length + 32), out var read, out var written);
            _html.Advance(written);
            text = text[read..];
        }
    }
}
