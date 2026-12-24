using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Content;
using Aronia.Reading;

namespace Aronia.Core.Tests;

/// <summary>Edge cases from review: malformed table/head structure, block separation inside inline wrappers, raw text, links, dropped attributes and issue selection.</summary>
public sealed class HtmlInputEdgeCaseTests
{
    private static HashSet<string> Words(HtmlResult result) =>
        Regex.Matches(RichText.FromJson(result.Document).ToPlainText(), "[A-Za-z0-9]+")
            .Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void Head_unquoted_attribute_with_apostrophe_keeps_the_document()
    {
        var result = Html.ToRichText("<head><meta content=Let's></head><p>body text here</p>");
        Assert.Equal(["body", "text", "here"], Words(result));
    }

    [Fact]
    public void Table_colgroup_without_end_tag_keeps_the_table_content()
    {
        var result = Html.ToRichText("<table><colgroup><col><col><tr><td>Cell</td></tr></table>");
        var table = Assert.Single(result.Document["content"]!.AsArray());
        Assert.Equal("table", (string?)table!["type"]);
        var cell = table!["content"]![0]!["content"]![0]!;
        Assert.Equal("Cell", (string?)cell["content"]![0]!["content"]![0]!["text"]);
        Assert.Contains("element", result.Unsupported);
    }

    [Fact]
    public void Table_caption_closes_before_table_sections_and_colgroups()
    {
        foreach (var html in new[]
        {
            "<table><caption>Cap<tr><td>Cell</td></tr></table>",
            "<table><caption>Cap<thead><tr><th>Cell</th></tr></thead></table>",
            "<table><caption>Cap<tbody><tr><td>Cell</td></tr></tbody></table>",
            "<table><caption>Cap<tfoot><tr><td>Cell</td></tr></tfoot></table>",
            "<table><caption>Cap<colgroup><col><tr><td>Cell</td></tr></table>",
        })
        {
            var result = Html.ToRichText(html);
            var content = result.Document["content"]!.AsArray();
            Assert.Equal(2, content.Count);
            Assert.Equal("Cap", (string?)content[0]!["content"]![0]!["text"]);
            Assert.Equal("table", (string?)content[1]!["type"]);
            Assert.Contains("Cell", Words(result));
        }
    }

    [Fact]
    public void Inline_blocks_are_separated_from_following_text()
    {
        var cases = new (string Html, string[] Words)[]
        {
            ("<h2><a href=/x><div>Title</div></a><span>Sub</span></h2>", ["Title", "Sub"]),
            ("<h2><span><div>one</div></span>two</h2>", ["one", "two"]),
            ("<p><span><noscript>one</noscript></span>two</p>", ["one", "two"]),
            ("<pre>a<hr>b</pre>", ["a", "b"]),
            ("<p><strong><div>left</div></strong>right</p>", ["left", "right"]),
            ("<p><span><noscript>first</noscript></span>second</p>", ["first", "second"]),
        };
        foreach (var (html, expected) in cases)
        {
            var words = Words(Html.ToRichText(html));
            foreach (var word in expected)
            {
                Assert.True(words.Contains(word), $"'{word}' is missing or joined in {html}: [{string.Join(", ", words)}]");
            }
        }

        var text = RichText.FromJson(Html.ToRichText("<pre>a<hr>b</pre>").Document).ToPlainText();
        Assert.Equal("a\nb", text);
    }

    [Fact]
    public void Named_entity_colon_tab_and_newline_are_decoded_in_attributes_before_link_safety()
    {
        foreach (var href in new[] { "javascript&colon;alert(1)", "java&Tab;script:alert(1)", "java&NewLine;script:alert(1)" })
        {
            var result = Html.ToRichText($"<p><a href=\"{href}\">bad</a></p>");
            Assert.Contains("unsafeLink", result.Unsupported);
            var marks = result.Document["content"]![0]!["content"]![0]!["marks"];
            Assert.Null(marks);
        }
    }

    [Fact]
    public void Self_closing_counts_only_for_svg_and_math()
    {
        var result = Html.ToRichText("<p>before</p><script/>alert(1)</script><style/>alert(2)</style><title/>alert(3)</title><template/>alert(4)</template><p>after</p>");
        var words = Words(result);
        Assert.DoesNotContain("alert", words);
        Assert.Contains("before", words);
        Assert.Contains("after", words);
        Assert.Equal(["element", "script", "style"], result.Unsupported);
    }

    [Fact]
    public void New_anchor_closes_the_open_anchor()
    {
        var result = Html.ToRichText("<p><a href=/a>one <a href=/b>two</a></p>");
        var nodes = result.Document["content"]![0]!["content"]!.AsArray();
        var first = nodes.First(n => ((string?)n!["text"])!.Contains("one", StringComparison.Ordinal))!;
        var second = nodes.First(n => ((string?)n!["text"])!.Contains("two", StringComparison.Ordinal))!;
        Assert.Equal("/a", (string?)first["marks"]![0]!["attrs"]!["href"]);
        Assert.Equal("/b", (string?)second["marks"]![0]!["attrs"]!["href"]);
    }

    [Theory]
    [InlineData("<a name=top><table><tr><td><a href=/a>A</a></td><td>B</td></tr><tr><td>C</td></tr></table>", "table(tableRow(tableCell(A=/a) tableCell(B)) tableRow(tableCell(C)))")]
    [InlineData("<a name=top><ul><li><a href=/a>A</a> x</li><li>B</li></ul>", "bulletList(listItem(A=/a  x) listItem(B))")]
    [InlineData("<a href=/x><blockquote><p>q <a href=/y>y</a></p><p>w</p></blockquote></a>", "blockquote(q =/x y=/y w=/x)")]
    public void New_anchor_keeps_the_structure_opened_inside_an_open_anchor(string html, string expected)
    {
        static string Outline(JsonNode? node)
        {
            if ((string?)node!["type"] == "text")
            {
                return (string?)node["text"] + (node["marks"] is JsonArray marks ? "=" + (string?)marks[0]!["attrs"]!["href"] : "");
            }
            var inner = string.Join(" ", (node["content"] as JsonArray ?? []).Select(Outline));
            return (string?)node["type"] is "paragraph" or "doc" ? inner : $"{(string?)node["type"]}({inner})";
        }
        Assert.Equal(expected, Outline(Html.ToRichText(html).Document));
    }

    [Fact]
    public void Style_and_event_attributes_on_li_tr_and_td_are_reported()
    {
        var result = Html.ToRichText("<ul><li style=\"x\" onclick=\"y()\">Item</li></ul><table><tr style=\"x\" onclick=\"y()\"><td onmouseover=\"z()\" style=\"x\">Cell</td></tr></table>");
        var attributes = result.Issues.Where(i => i.Kind == "attribute").Select(i => i.Name).ToList();
        Assert.Equal(6, attributes.Count);
        Assert.Contains("style", attributes);
        Assert.Contains("onclick", attributes);
        Assert.Contains("onmouseover", attributes);
        Assert.Contains("attribute", result.Unsupported);
    }

    [Fact]
    public void Each_kind_and_name_survives_the_issue_cap_and_real_losses_rank_first()
    {
        var html = string.Concat(Enumerable.Repeat("<span>x</span>", 100))
            + "<font>word</font>"
            + "<svg>gone</svg><!--comment-->"
            + "<a href=\"javascript:alert(1)\">bad</a>";
        var result = Html.ToRichText(html);
        Assert.Equal(Html.MaxIssues, result.Issues.Count);
        Assert.True(result.OmittedIssues > 0);
        Assert.Contains(result.Issues, i => i.Kind == "element" && i.Name == "span");
        Assert.Contains(result.Issues, i => i.Kind == "element" && i.Name == "font");
        Assert.Contains(result.Issues, i => i.Kind == "element" && i.Name == "svg");
        Assert.Contains(result.Issues, i => i.Kind == "comment");
        Assert.Contains(result.Issues, i => i.Kind == "unsafeLink");
        Assert.Equal(["comment", "element", "unsafeLink"], result.Unsupported);
    }
}
