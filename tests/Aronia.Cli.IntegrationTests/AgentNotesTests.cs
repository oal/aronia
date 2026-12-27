using System.Text;
using System.Text.RegularExpressions;
using Aronia.TestStorage;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// The notes for coding agents and the docs: they stay small, since agents read them whole and nobody else cuts them. The root
/// <c>AGENTS.md</c> names each area's own notes, since not every tool finds those by itself, and links lead to files that exist.
/// </summary>
public sealed partial class AgentNotesTests
{
    /// <summary>What a file may hold, in kB, by the first pattern it matches.</summary>
    private static readonly (string Pattern, int Limit)[] Defaults =
    [
        (@"^AGENTS\.md$", 16),
        (@"AGENTS\.md$", 8),
        (@"^docs/adr/", 10),
        (@"^docs/plans/", 15),
        (@"^docs/spec/", 30),
    ];

    /// <summary>
    /// Files over their default when the limits were made (2026-12-27). An entry goes down as its file shrinks, and leaves once the
    /// file is within its default, if it has one. Only the maintainer raises one or adds one: make room in the file instead.
    /// </summary>
    private static readonly Dictionary<string, int> Larger = new(StringComparer.Ordinal)
    {
        ["GLOSSARY.md"] = 37,
        ["docs/adr/0017-one-query-engine-rest-and-graphql.md"] = 19,
        ["docs/adr/0022-event-consumers-read-in-transaction-order.md"] = 45,
        ["docs/perf/actions.md"] = 25,
        ["docs/perf/sqlite.md"] = 8,
        ["docs/perf/v1.md"] = 27,
        ["docs/plans/sorting.md"] = 19,
        ["docs/plans/statistics.md"] = 67,
        ["docs/spec/02-architecture.md"] = 76,
        ["docs/spec/03-content-model.md"] = 156,
        ["docs/spec/04-schema.md"] = 166,
        ["docs/spec/05-storage.md"] = 88,
        ["docs/spec/06-api.md"] = 258,
        ["docs/spec/07-frontend.md"] = 262,
        ["docs/spec/08-agents.md"] = 180,
        ["docs/spec/09-security.md"] = 204,
        ["docs/spec/10-platform.md"] = 156,
        ["docs/spec/11-dx-testing.md"] = 118,
        ["docs/spec/13-admin.md"] = 298,
        ["packages/admin/AGENTS.md"] = 18,
        ["packages/admin/DESIGN.md"] = 49,
        ["scripts/AGENTS.md"] = 17,
        ["src/Aronia.Core/Query/AGENTS.md"] = 12,
    };

    /// <summary>Written by tools, so nobody trims them.</summary>
    private static readonly HashSet<string> Generated = ["docs/reference/cli.md", "docs/perf/releases.md", "docs/perf/trend.md"];

    /// <summary>How far, in kB, a limit in <see cref="Larger"/> may be above its file: room for a few branches that are open at once.</summary>
    private const int Slack = 20;

    private static readonly string[] Areas = ["src", "packages", "tests", "scripts", "templates", "samples"];
    private static readonly HashSet<string> Skipped = ["bin", "obj", "node_modules", "dist", "artifacts", "data", "content"];

    private static IEnumerable<string> Notes(string folder)
    {
        var own = Path.Combine(folder, "AGENTS.md");
        return (File.Exists(own) ? new[] { own } : [])
            .Concat(Directory.EnumerateDirectories(folder).Where(d => !Skipped.Contains(Path.GetFileName(d))).SelectMany(Notes));
    }

    private static string[] AreaNotes() => [.. Areas.SelectMany(a => Notes(Repo.PathOf(a)))];

    private static IEnumerable<string> Docs() => Directory.EnumerateFiles(Repo.PathOf("docs"), "*.md", SearchOption.AllDirectories);

    /// <summary>The files a document links to, outside code.</summary>
    private static IEnumerable<(string Link, string Path)> Links(string file)
    {
        var text = Code().Replace(Fence().Replace(File.ReadAllText(file), ""), "");
        return Link().Matches(text).Select(m => m.Groups[1].Value)
            .Where(l => !l.StartsWith('#') && !l.StartsWith('/') && !Scheme().IsMatch(l))
            .Select(l => (l, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, l.Split('#')[0]))));
    }

    /// <summary>Every problem in full: xUnit's own message for a collection cuts them short.</summary>
    private static void None(IEnumerable<string> problems)
    {
        var all = problems.ToArray();
        Assert.True(all.Length == 0, string.Join('\n', all));
    }

    private static string Relative(string file) => Path.GetRelativePath(Repo.Root, file).Replace('\\', '/');

    /// <summary>In UTF-8 with bare newlines, so a checkout on Windows counts the same.</summary>
    private static int Size(string path) => Encoding.UTF8.GetByteCount(File.ReadAllText(Repo.PathOf(path.Split('/'))).ReplaceLineEndings("\n"));

    [Fact]
    public void The_notes_and_docs_stay_within_their_limits()
    {
        var files = Docs().Concat(AreaNotes()).Select(Relative).Concat(["AGENTS.md", "GLOSSARY.md", "packages/admin/DESIGN.md"]).Where(f => !Generated.Contains(f)).ToArray();
        var problems = new List<string>();
        foreach (var file in files)
        {
            var normal = Defaults.Where(d => Regex.IsMatch(file, d.Pattern)).Select(d => (int?)d.Limit).FirstOrDefault();
            var size = Size(file);
            if (Larger.TryGetValue(file, out var larger))
            {
                if (size <= normal * 1000)
                {
                    problems.Add($"{file} is within the default of {normal} kB now: remove its entry from AgentNotesTests.Larger.");
                }
                else if (larger * 1000 - size > Slack * 1000)
                {
                    problems.Add($"{file} has shrunk to {size} bytes: lower its limit of {larger} kB in AgentNotesTests.Larger.");
                }
            }
            if ((Larger.ContainsKey(file) ? larger : normal) is not { } limit)
            {
                problems.Add($"{file} has no place: docs/ holds adr, plans, reference, spec and what scripts/perf writes in perf. Other measurements and research go in the pull request or the issue (AGENTS.md, What to write down).");
            }
            else if (size > limit * 1000)
            {
                problems.Add($"{file} is {size} bytes, over its {limit} kB. Cut what the code says, history and \"as built\" notes from it; don't raise the limit (AGENTS.md, What to write down).");
            }
        }
        problems.AddRange(Larger.Keys.Except(files).Select(f => $"{f} is gone: remove its entry from AgentNotesTests.Larger."));
        None(problems);
    }

    [Fact]
    public void The_root_notes_name_every_areas_notes()
    {
        var named = Links(Repo.PathOf("AGENTS.md")).Select(l => l.Path).ToHashSet(StringComparer.Ordinal);
        var areas = AreaNotes();
        Assert.NotEmpty(areas);
        None(areas.Where(a => !named.Contains(a)).Select(a => $"{Path.GetRelativePath(Repo.Root, a)} is not linked from the root AGENTS.md: add it to the table there."));
    }

    [Fact]
    public void Links_in_the_notes_and_the_docs_lead_to_files()
    {
        var files = new[] { "AGENTS.md", "README.md", "CONTRIBUTING.md", "GLOSSARY.md" }.Select(f => Repo.PathOf(f))
            .Concat(AreaNotes())
            .Concat(Docs());
        None(files.SelectMany(f => Links(f).Where(l => !Path.Exists(l.Path))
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
