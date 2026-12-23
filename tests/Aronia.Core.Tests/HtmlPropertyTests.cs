using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Content;
using Aronia.Reading;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// Random HTML conversion invariants: every input converts without an exception, the document passes the validator and
/// (about a third of the inputs carry one) a field's allow-list, every word of text outside the excluded elements
/// (script, style, template, title, comments, svg, math) is in the result, words of different blocks are never joined,
/// and excluded elements give no text. ARONIA_HTML_PROPERTY_ITERATIONS lengthens a run.
/// </summary>
public sealed class HtmlPropertyTests
{
    private static readonly Dictionary<(string Nodes, string Marks), FieldSchema> Fields = [];
    private static readonly Regex WordPattern = new("[A-Za-z0-9]+", RegexOptions.CultureInvariant);

    private static int Iterations =>
        int.TryParse(Environment.GetEnvironmentVariable("ARONIA_HTML_PROPERTY_ITERATIONS"), out var n) && n > 0 ? n
        : int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var p) && p > 0 ? p
        : 150;

    private static int Seed =>
        int.TryParse(Environment.GetEnvironmentVariable("ARONIA_HTML_PROPERTY_SEED"), out var s) ? s
        : int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"), out var p) ? p
        : 20261223;

    [Fact]
    public void Random_html_keeps_every_word_and_passes_the_validator_and_allow_list()
    {
        for (var i = 0; i < Iterations; i++)
        {
            var generator = new Generator(new Random(Seed + i));
            var (html, expected, excluded, allow) = generator.Document();
            HtmlResult result;
            try
            {
                result = Html.ToRichText(html, allow: allow);
            }
            catch (Exception ex)
            {
                Assert.Fail($"Iteration {i} threw {ex.GetType().Name}: {ex.Message}\nHTML: {html}\nAllow: {AllowText(allow)}");
                return;
            }
            try
            {
                RichTextValidator.Validate("body", result.Document);
                if (allow is not null)
                {
                    RichTextValidator.CheckAllowed(FieldFor(allow), result.Document, "/fields/body");
                }
            }
            catch (ProblemException ex)
            {
                Assert.Fail($"Iteration {i} gave an invalid document: {ex.Problem.Detail} ({ex.Problem.Errors?.FirstOrDefault()?.Pointer})\nHTML: {html}\nAllow: {AllowText(allow)}\nDocument: {result.Document.ToJsonString()}");
            }
            var plain = RichText.FromJson(result.Document).ToPlainText();
            var words = WordPattern.Matches(plain).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
            foreach (var word in expected)
            {
                if (!words.Contains(word))
                {
                    Assert.Fail($"Iteration {i}: the word '{word}' is missing (or joined to a neighbour)\nHTML: {html}\nAllow: {AllowText(allow)}\nText: {plain}\nDocument: {result.Document.ToJsonString()}");
                }
            }
            foreach (var word in excluded)
            {
                if (words.Contains(word))
                {
                    Assert.Fail($"Iteration {i}: text '{word}' from an excluded element or comment appeared\nHTML: {html}\nText: {plain}");
                }
            }
        }
    }

    private static string AllowText(HtmlAllow? allow) =>
        allow is null ? "(all)" : $"nodes=[{string.Join(",", allow.Nodes ?? [])}] marks=[{string.Join(",", allow.Marks ?? [])}]";

    private static FieldSchema FieldFor(HtmlAllow allow)
    {
        var key = (string.Join(",", allow.Nodes ?? []), string.Join(",", allow.Marks ?? []));
        lock (Fields)
        {
            if (Fields.TryGetValue(key, out var cached))
            {
                return cached;
            }
            var allowJson = new JsonObject
            {
                ["nodes"] = new JsonArray([.. (allow.Nodes ?? []).Select(n => (JsonNode)n)]),
                ["marks"] = new JsonArray([.. (allow.Marks ?? []).Select(m => (JsonNode)m)]),
            }.ToJsonString();
            var manifest = $$"""
                {
                  "formatVersion": 1, "hash": "sha256:html-property",
                  "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
                  "types": [
                    { "key": "page", "name": "Page", "kind": "page", "localized": false, "titleField": "heading",
                      "route": { "tokens": ["parent", "slug"], "tree": true },
                      "fields": [
                        { "key": "slug", "kind": "slug", "required": true, "builtIn": true },
                        { "key": "heading", "kind": "text", "required": true },
                        { "key": "body", "kind": "richText", "default": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [] },
                          "allow": {{allowJson}} }
                      ] }
                  ]
                }
                """;
            var schema = ContentSchema.Parse(manifest);
            var field = schema.FindType("page")!.FindField("body")!;
            Fields[key] = field;
            return field;
        }
    }

    private static readonly string[] AllNodes =
        ["paragraph", "heading", "bulletList", "orderedList", "blockquote", "codeBlock", "table", "horizontalRule", "hardBreak"];

    private static readonly string[] AllMarks =
        ["bold", "italic", "underline", "strike", "code", "subscript", "superscript", "link"];

    private sealed class Generator(Random random)
    {
        private int _token;
        private readonly List<string> _expected = [];
        private readonly List<string> _excluded = [];
        private readonly StringBuilder _html = new();

        public (string Html, IReadOnlyList<string> Expected, IReadOnlyList<string> Excluded, HtmlAllow? Allow) Document()
        {
            if (random.Next(4) == 0)
            {
                _html.Append("<head><title>");
                ExcludedWord();
                _html.Append("</title><meta charset=\"utf-8\"><meta content=Let's><style>");
                ExcludedWord();
                _html.Append("</style>");
                if (random.Next(2) == 0)
                {
                    _html.Append("</head>");
                }
                if (random.Next(2) == 0)
                {
                    _html.Append("<body>");
                }
            }
            var blocks = random.Next(1, 5);
            for (var i = 0; i < blocks && _html.Length < 3500; i++)
            {
                Block(0);
            }
            var allow = random.Next(3) == 0 ? RandomAllow() : null;
            return (_html.ToString(), _expected, _excluded, allow);
        }

        private HtmlAllow RandomAllow()
        {
            var nodes = new List<string> { "paragraph" };
            foreach (var node in AllNodes.Skip(1))
            {
                if (random.Next(2) == 0)
                {
                    nodes.Add(node);
                }
            }
            var marks = AllMarks.Where(_ => random.Next(2) == 0).ToList();
            return new HtmlAllow(nodes, marks);
        }

        private string Word()
        {
            var word = $"w{++_token}";
            _expected.Add(word);
            return word;
        }

        private string ExcludedWord()
        {
            var word = $"x{++_token}";
            _excluded.Add(word);
            return word;
        }

        private string Attr()
        {
            var parts = new List<string>();
            var count = random.Next(0, 4);
            for (var i = 0; i < count; i++)
            {
                parts.Add(random.Next(8) switch
                {
                    0 => "onclick=\"x()\"",
                    1 => "style=\"color:red\"",
                    2 => "onmouseover=\"y()\"",
                    3 => random.Next(2) == 0 ? "style=\"font-weight:normal\"" : "title=\"T\"",
                    4 => $"data-n{i}=\"{ExcludedWord()}\"",
                    5 => "class=\"c\"",
                    6 => "id=\"i\"",
                    _ => "unknown=\"u\"",
                });
            }
            return parts.Count == 0 ? "" : " " + string.Join(" ", parts);
        }

        private void Block(int depth)
        {
            var kind = random.Next(depth >= 3 ? 8 : 13);
            switch (kind)
            {
                case 0:
                    _html.Append("<p").Append(Attr()).Append('>');
                    Inline(depth + 1);
                    _html.Append("</p>");
                    break;
                case 1:
                    var level = random.Next(1, 7);
                    _html.Append($"<h{level}").Append(Attr()).Append('>');
                    Inline(depth + 1);
                    if (random.Next(5) == 0)
                    {
                        Block(depth + 1);
                    }
                    _html.Append($"</h{level}>");
                    break;
                case 2:
                    _html.Append("<div").Append(Attr()).Append('>');
                    if (random.Next(3) == 0)
                    {
                        Inline(depth + 1);
                    }
                    Block(depth + 1);
                    if (random.Next(2) == 0)
                    {
                        Block(depth + 1);
                    }
                    _html.Append("</div>");
                    break;
                case 3:
                    List(depth, random.Next(2) == 0);
                    break;
                case 4:
                    _html.Append("<blockquote>");
                    Block(depth + 1);
                    if (random.Next(2) == 0)
                    {
                        Block(depth + 1);
                    }
                    _html.Append("</blockquote>");
                    break;
                case 5:
                    _html.Append("<pre>");
                    var pieces = random.Next(1, 4);
                    for (var i = 0; i < pieces; i++)
                    {
                        if (i > 0)
                        {
                            _html.Append(' ');
                        }
                        switch (random.Next(5))
                        {
                            case 0:
                                _html.Append("<div>").Append(Word()).Append("</div>");
                                break;
                            case 1:
                                _html.Append("<code class=\"language-cs\">").Append(Word()).Append("&#10;").Append(Word()).Append("</code>");
                                break;
                            case 2:
                                _html.Append(Word()).Append("<br>").Append(Word());
                                break;
                            case 4:
                                _html.Append(Word()).Append("<hr>").Append(Word());
                                break;
                            default:
                                _html.Append("<span>").Append(Word()).Append("</span>");
                                break;
                        }
                    }
                    _html.Append("</pre>");
                    break;
                case 6:
                    Table(depth);
                    break;
                case 7:
                    _html.Append("<p>").Append(InlineFragment(depth + 1)).Append("</p>");
                    break;
                case 8:
                    _html.Append("<section>");
                    Block(depth + 1);
                    _html.Append("</section>");
                    break;
                case 9:
                    _html.Append("<figure>");
                    Inline(depth + 1);
                    Block(depth + 1);
                    _html.Append("</figure>");
                    break;
                case 10:
                    _html.Append("<noscript>").Append("<p>").Append(Word()).Append("</p></noscript>");
                    break;
                case 11:
                    _html.Append("<object>").Append(Word()).Append("</object>");
                    break;
                default:
                    _html.Append("<video><p>").Append(Word()).Append("</p></video>");
                    break;
            }
            if (random.Next(5) == 0)
            {
                _html.Append("<hr>");
            }
            if (random.Next(6) == 0)
            {
                ExcludedSnippet();
            }
            _html.Append('\n');
        }

        private void ExcludedSnippet()
        {
            switch (random.Next(8))
            {
                case 0:
                    _html.Append("<script>").Append(ExcludedWord()).Append("</script>");
                    break;
                case 1:
                    _html.Append("<style>").Append(ExcludedWord()).Append("</style>");
                    break;
                case 2:
                    _html.Append("<template>").Append(ExcludedWord()).Append("</template>");
                    break;
                case 3:
                    _html.Append("<svg><p>").Append(ExcludedWord()).Append("</p></svg>");
                    break;
                case 4:
                    _html.Append("<math>").Append(ExcludedWord()).Append("</math>");
                    break;
                case 5:
                    _html.Append("<!--").Append(ExcludedWord()).Append("-->");
                    break;
                case 6:
                    _html.Append("<svg/>");
                    break;
                default:
                    _html.Append("<script/>").Append(ExcludedWord()).Append("</script><style/>").Append(ExcludedWord()).Append("</style>");
                    break;
            }
        }

        private void List(int depth, bool ordered)
        {
            var tag = ordered ? "ol" : "ul";
            var start = ordered && random.Next(3) == 0 ? " start=\"3\"" : "";
            _html.Append('<').Append(tag).Append(start).Append('>');
            var parts = random.Next(1, 4);
            for (var i = 0; i < parts; i++)
            {
                switch (random.Next(5))
                {
                    case 0:
                        _html.Append("<li>").Append(Word());
                        if (random.Next(2) == 0)
                        {
                            _html.Append(' ');
                            Inline(depth + 1);
                        }
                        _html.Append("</li>");
                        break;
                    case 1:
                        _html.Append("<li>");
                        Block(depth + 1);
                        _html.Append("</li>");
                        break;
                    case 2:
                        // A nested list directly in the list joins the previous item.
                        List(depth + 1, !ordered);
                        break;
                    case 3:
                        _html.Append("<p>").Append(Word()).Append("</p>");
                        break;
                    default:
                        _html.Append(Word()).Append(' ');
                        break;
                }
            }
            _html.Append("</").Append(tag).Append('>');
        }

        private void Table(int depth)
        {
            _html.Append("<table>");
            if (random.Next(4) == 0)
            {
                _html.Append("<colgroup><col>");
                if (random.Next(2) == 0)
                {
                    _html.Append("<col>");
                }
                if (random.Next(2) == 0)
                {
                    _html.Append("</colgroup>");
                }
            }
            if (random.Next(3) == 0)
            {
                _html.Append("<caption>").Append(Word());
                if (random.Next(2) == 0)
                {
                    _html.Append("</caption>");
                }
            }
            if (random.Next(4) == 0)
            {
                _html.Append(" stray ").Append(Word()).Append(' ');
            }
            var sections = random.Next(2);
            if (sections == 1)
            {
                _html.Append("<thead>");
            }
            Rows(depth, random.Next(1, 3));
            if (sections == 1)
            {
                _html.Append("</thead><tbody>");
                Rows(depth, random.Next(1, 3));
                _html.Append("</tbody>");
            }
            _html.Append("</table>");
        }

        private void Rows(int depth, int count)
        {
            for (var r = 0; r < count; r++)
            {
                _html.Append("<tr>");
                var cells = random.Next(1, 4);
                for (var c = 0; c < cells; c++)
                {
                    var tag = random.Next(4) == 0 ? "th" : "td";
                    var attrs = random.Next(5) == 0 ? " colspan=\"2\"" : "";
                    _html.Append('<').Append(tag).Append(attrs).Append('>');
                    if (random.Next(4) == 0)
                    {
                        _html.Append("<p>").Append(Word()).Append("</p>");
                    }
                    else
                    {
                        _html.Append(Word());
                    }
                    _html.Append("</").Append(tag).Append('>');
                }
                if (random.Next(5) == 0)
                {
                    _html.Append("<div>").Append(Word()).Append("</div>");
                }
                if (random.Next(6) == 0)
                {
                    _html.Append(' ').Append(Word()).Append(' ');
                }
                _html.Append("</tr>");
            }
        }

        private void Inline(int depth)
        {
            var parts = random.Next(1, 5);
            for (var i = 0; i < parts; i++)
            {
                if (i > 0)
                {
                    _html.Append(' ');
                }
                _html.Append(InlineFragment(depth));
            }
        }

        private string InlineFragment(int depth)
        {
            if (depth > 4)
            {
                return Word();
            }
            switch (random.Next(18))
            {
                case 0:
                    return Word();
                case 1:
                    return "<b" + Attr() + ">" + Inner(depth) + "</b>";
                case 2:
                    return "<i>" + Inner(depth) + "</i>";
                case 3:
                    return "<strong>" + Inner(depth) + "</strong>";
                case 4:
                    return "<u>" + Inner(depth) + "</u>";
                case 5:
                    return "<s>" + Inner(depth) + "</s>";
                case 6:
                    return "<code>" + Inner(depth) + "</code>";
                case 7:
                    return "<sub>" + Word() + "</sub>";
                case 8:
                    return "<sup>" + Word() + "</sup>";
                case 9:
                    var href = random.Next(6) switch
                    {
                        0 => "https://example.org/x",
                        1 => "/relative",
                        2 => "javascript:alert(1)",
                        3 => "",
                        4 => "#anchor",
                        _ => "mailto:editor@example.org",
                    };
                    var target = random.Next(4) == 0 ? " target=\"_blank\"" : "";
                    return "<a href=\"" + href + "\"" + target + ">" + Inner(depth) + "</a>";
                case 10:
                    return "<a name=\"top\">" + Inner(depth) + "</a>";
                case 11:
                    return "<span>" + Inner(depth) + "</span>";
                case 12:
                    return "<font>" + Inner(depth) + "</font>";
                case 13:
                    return "<br>" + Word();
                case 14:
                    return random.Next(3) == 0
                        ? "<img src=\"x.png\" alt=\"" + ExcludedWord() + "\">"
                        : "<textarea>" + Word() + "</textarea>";
                case 15:
                {
                    // A block at the end of an inline wrapper, immediately followed by a word: each must be separate.
                    var block = random.Next(3) switch { 0 => "p", 1 => "div", _ => "noscript" };
                    var (open, close) = random.Next(3) switch
                    {
                        0 => ("<a href=\"/x\">", "</a>"),
                        1 => ("<span>", "</span>"),
                        _ => ("<strong>", "</strong>"),
                    };
                    return open + "<" + block + ">" + Word() + "</" + block + ">" + close + Word();
                }
                case 16:
                    return "<span><noscript>" + Word() + "</noscript></span>" + Word();
                default:
                    return random.Next(3) switch
                    {
                        0 => "<b style=\"font-weight:normal\">" + Word() + "</b>",
                        1 => "&amp;" + Word(),
                        _ => "<![CDATA[" + Word() + "]]>",
                    };
            }
        }

        private string Inner(int depth)
        {
            if (random.Next(8) == 0)
            {
                // An inline element holding blocks, with or without spaces around them.
                var space = random.Next(2) == 0 ? "" : " ";
                return space + "<p>" + Word() + "</p>" + space + "<p>" + Word() + "</p>" + space;
            }
            return random.Next(4) == 0 ? InlineFragment(depth + 1) + " " + Word() : Word();
        }
    }
}
