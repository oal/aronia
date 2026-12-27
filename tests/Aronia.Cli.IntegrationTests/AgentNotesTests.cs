using System.Text.RegularExpressions;
using Aronia.TestStorage;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// The notes for coding agents: every session loads the root <c>AGENTS.md</c>, so it stays small, and it names each area's
/// own notes, since not every tool finds those by itself. The links in the notes and the docs lead to files that exist.
/// </summary>
public sealed partial class AgentNotesTests
{
    private const int MaxRootBytes = 16 * 1024;

    private static readonly string[] Areas = ["src", "packages", "tests", "scripts", "templates", "samples"];
    private static readonly HashSet<string> Skipped = ["bin", "obj", "node_modules", "dist", "artifacts", "data", "content"];

    private static IEnumerable<string> Notes(string folder)
    {
        var own = Path.Combine(folder, "AGENTS.md");
        return (File.Exists(own) ? new[] { own } : [])
            .Concat(Directory.EnumerateDirectories(folder).Where(d => !Skipped.Contains(Path.GetFileName(d))).SelectMany(Notes));
    }

    private static string[] AreaNotes() => [.. Areas.SelectMany(a => Notes(Repo.PathOf(a)))];

    /// <summary>The files a document links to, outside code.</summary>
    private static IEnumerable<(string Link, string Path)> Links(string file)
    {
        var text = Code().Replace(Fence().Replace(File.ReadAllText(file), ""), "");
        return Link().Matches(text).Select(m => m.Groups[1].Value)
            .Where(l => !l.StartsWith('#') && !l.StartsWith('/') && !Scheme().IsMatch(l))
            .Select(l => (l, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, l.Split('#')[0]))));
    }

    [Fact]
    public void The_root_notes_stay_small()
    {
        var size = new FileInfo(Repo.PathOf("AGENTS.md")).Length;
        Assert.True(size <= MaxRootBytes, $"AGENTS.md is {size} bytes, over {MaxRootBytes}: every session loads it. Move what one area needs to that area's AGENTS.md.");
    }

    [Fact]
    public void The_root_notes_name_every_areas_notes()
    {
        var named = Links(Repo.PathOf("AGENTS.md")).Select(l => l.Path).ToHashSet(StringComparer.Ordinal);
        var areas = AreaNotes();
        Assert.NotEmpty(areas);
        Assert.Empty(areas.Where(a => !named.Contains(a)).Select(a => $"{Path.GetRelativePath(Repo.Root, a)} is not in AGENTS.md's table."));
    }

    [Fact]
    public void Links_in_the_notes_and_the_docs_lead_to_files()
    {
        var files = new[] { "AGENTS.md", "README.md", "CONTRIBUTING.md", "GLOSSARY.md" }.Select(f => Repo.PathOf(f))
            .Concat(AreaNotes())
            .Concat(Directory.EnumerateFiles(Repo.PathOf("docs"), "*.md", SearchOption.AllDirectories));
        Assert.Empty(files.SelectMany(f => Links(f).Where(l => !Path.Exists(l.Path))
            .Select(l => $"{Path.GetRelativePath(Repo.Root, f)} links to {l.Link}, which doesn't exist.")));
    }

    [GeneratedRegex(@"^\s*(`{3,}|~{3,}).*?^\s*\1", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Fence();

    [GeneratedRegex(@"(`+)[^`]+\1")]
    private static partial Regex Code();

    [GeneratedRegex(@"\]\(([^)\s]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"^[a-z][a-z+.-]*:")]
    private static partial Regex Scheme();
}
