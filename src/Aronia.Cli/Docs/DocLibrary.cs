using System.Text;

namespace Aronia.Cli.Docs;

/// <summary>One embedded docs page: its id (the path without .md, and <c>index</c> for the docs front page), title, summary, tags and Markdown.</summary>
internal sealed record DocPage(string Id, string Title, string Summary, IReadOnlyList<string> Tags, string Markdown, ParsedDoc Parsed);

/// <summary>
/// The documentation snapshot embedded in the CLI as plain resources:
/// <c>Aronia.Cli.Docs.pages/&lt;path&gt;.md</c>, written by <c>scripts/import-docs.mjs</c>.
/// </summary>
internal sealed class DocLibrary
{
    public const string ResourcePrefix = "Aronia.Cli.Docs.pages/";

    private readonly Dictionary<string, DocPage> _byId;
    private readonly List<DocPage> _pages;

    private DocLibrary(IEnumerable<(string Id, string Markdown)> pages)
    {
        var list = new List<DocPage>();
        foreach (var (id, markdown) in pages)
        {
            var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
            var parsed = DocMarkdown.Parse(normalized);
            list.Add(new DocPage(id, DocMarkdown.Title(parsed), DocMarkdown.Summary(parsed), DocMarkdown.ParseTags(normalized), normalized, parsed));
        }
        _pages = list.OrderBy(page => page.Id == "index" ? "" : page.Id, StringComparer.Ordinal).ToList();
        _byId = _pages.ToDictionary(page => page.Id, StringComparer.Ordinal);
    }

    /// <summary>The pages, the docs front page first, then by path.</summary>
    public IReadOnlyList<DocPage> Pages => _pages;

    public IReadOnlyCollection<string> Ids => _byId.Keys;

    public DocPage? Find(string id) => _byId.GetValueOrDefault(id);

    public static DocLibrary FromPages(IEnumerable<(string Id, string Markdown)> pages) => new(pages);

    /// <summary>The pages embedded in the running CLI.</summary>
    public static DocLibrary Embedded => EmbeddedLibrary.Value;

    private static readonly Lazy<DocLibrary> EmbeddedLibrary = new(Load);

    private static DocLibrary Load()
    {
        var assembly = typeof(DocLibrary).Assembly;
        var pages = new List<(string Id, string Markdown)>();
        foreach (var name in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }
            var relative = name[ResourcePrefix.Length..].Replace('\\', '/');
            if (!relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"The embedded docs resource {name} is missing.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var id = relative.Equals("index.md", StringComparison.OrdinalIgnoreCase) ? "index" : relative[..^3];
            pages.Add((id, reader.ReadToEnd()));
        }
        if (pages.Count == 0)
        {
            throw new InvalidOperationException("No embedded docs pages were found.");
        }
        return new DocLibrary(pages);
    }
}
