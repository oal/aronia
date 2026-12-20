using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// Docs as tested artifacts (docs/spec/11-dx-testing.md#docs-as-tested-artifacts): every fenced code block whose info
/// string says <c>aronia-test</c> in the README and the docs runs against a test host of the sample site, so a documented
/// example can't rot. Each file runs on a fresh host, signed in and seeded with the sample's plan, its blocks in order
/// (a later block sees what an earlier one did). The kinds, by the block's language:
/// <list type="bullet">
/// <item><c>sh</c>: each line is a <c>aronia</c> command run in samples/ (exit 0 unless <c># exit N</c>; <c># expect TEXT</c>
/// checks the output; <c># =&gt; NAME=$.path</c> keeps a value of the JSON envelope as <c>$NAME</c> for later lines).</item>
/// <item><c>http</c>: requests (<c>METHOD /path</c>, headers, a blank line, a body), each checked by <c># =&gt; STATUS [TEXT]</c>
/// (2xx when it says nothing); Authoring API requests carry the session's token unless they name one.</item>
/// <item><c>graphql</c>: a document run on the Query API's GraphQL endpoint (<c># variables: {…}</c>), with no errors;
/// <c># =&gt; $.path = JSON</c> checks a value of the response.</item>
/// <item><c>yaml</c>: a plan, applied with <c>aronia apply</c>.</item>
/// </list>
/// A comment in an sh, http or graphql block is a directive, or prose in parentheses (<c># (the local developer)</c>):
/// anything else fails the block, so a misspelt directive can't pass by asserting nothing (M10-D).
/// </summary>
public sealed partial class DocExampleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A block: where it is, its language, and its lines.</summary>
    public sealed record DocBlock(string File, int Line, string Language, IReadOnlyList<string> Lines)
    {
        public override string ToString() => $"{File}:{Line}";
    }

    /// <summary>The documents scanned: the README, CONTRIBUTING and every Markdown page under docs/ (the generated CLI reference aside).</summary>
    private static IEnumerable<string> Documents() =>
        new[] { "README.md", "CONTRIBUTING.md" }.Concat(Directory.EnumerateFiles(Repo.PathOf("docs"), "*.md", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Repo.Root, f).Replace('\\', '/'))
            .Where(f => f != "docs/reference/cli.md")
            .Order(StringComparer.Ordinal));

    [GeneratedRegex(@"^(\s*)(`{3,}|~{3,})\s*(\S*)(.*)$")]
    private static partial Regex Fence();

    /// <summary>The aronia-test blocks of a document, in order.</summary>
    public static List<DocBlock> Blocks(string file)
    {
        var lines = File.ReadAllLines(Repo.PathOf(file));
        var blocks = new List<DocBlock>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (Fence().Match(lines[i]) is not { Success: true } open)
            {
                continue;
            }
            var indent = open.Groups[1].Value.Length;
            var fence = open.Groups[2].Value;
            var body = new List<string>();
            var start = i + 1;
            for (i++; i < lines.Length && !(lines[i].TrimStart().StartsWith(fence, StringComparison.Ordinal) && lines[i].Trim() == fence); i++)
            {
                body.Add(lines[i].Length >= indent && lines[i][..indent].Trim().Length == 0 ? lines[i][indent..] : lines[i].TrimStart());
            }
            if ((open.Groups[3].Value + open.Groups[4].Value).Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("aronia-test"))
            {
                blocks.Add(new DocBlock(file, start, open.Groups[3].Value.Replace("aronia-test", "", StringComparison.Ordinal), body));
            }
        }
        return blocks;
    }

    public static TheoryData<string> DocumentsWithBlocks()
    {
        var data = new TheoryData<string>();
        foreach (var file in Documents().Where(f => Blocks(f).Count > 0))
        {
            data.Add(file);
        }
        return data;
    }

    [Fact]
    public void The_key_examples_are_tested_blocks()
    {
        // CONTRIBUTING's walk through the sample, the CLI's main flows, a Query API call, a GraphQL query and a plan.
        var all = Documents().SelectMany(Blocks).ToList();
        Assert.Contains(all, b => b.File == "CONTRIBUTING.md" && b.Language == "sh");
        Assert.Contains(all, b => b.File == "CONTRIBUTING.md" && b.Language == "http");
        Assert.Contains(all, b => b.File == "docs/spec/06-api.md" && b.Language == "http");
        Assert.Contains(all, b => b.File == "docs/spec/06-api.md" && b.Language == "graphql");
        Assert.Contains(all, b => b.File == "docs/spec/08-agents.md" && b.Language == "sh");
        Assert.Contains(all, b => b.File == "docs/spec/08-agents.md" && b.Language == "yaml");
        Assert.All(all, b => Assert.True(b.Language is "sh" or "http" or "graphql" or "yaml", $"{b}: aronia-test blocks are sh, http, graphql or yaml, not '{b.Language}'"));
    }

    [Theory]
    [MemberData(nameof(DocumentsWithBlocks))]
    public Task Its_aronia_test_blocks_run_against_the_sample(string file) => RunAsync(Blocks(file));

    [Fact]
    public async Task A_comment_that_is_neither_a_directive_nor_prose_fails_its_block()
    {
        // A misspelt directive would otherwise assert nothing.
        foreach (var block in new[]
        {
            new DocBlock("test.md", 1, "sh", ["aronia find article   # expcet Layering for autumn hikes"]),
            new DocBlock("test.md", 1, "http", ["GET /api/query/v1/sites/main/resolve?path=/about", "# =>200"]),
            new DocBlock("test.md", 1, "graphql", ["query { __typename }", "# expect $.data.__typename = \"Query\""]),
        })
        {
            var failed = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync([block]));
            Assert.Contains("isn't a directive", failed.Message, StringComparison.Ordinal);
        }
        // Prose in parentheses, and the directives, pass.
        await RunAsync([
            new DocBlock("test.md", 1, "sh", ["aronia find article   # (the sample's articles); expect Layering for autumn hikes"]),
            new DocBlock("test.md", 1, "graphql", ["query { __typename }", "# (the root type)", "# => $.data.__typename = \"Query\""]),
        ]);
    }

    private static async Task RunAsync(IReadOnlyList<DocBlock> blocks)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var block in blocks)
        {
            switch (block.Language)
            {
                case "sh":
                    await RunCommandsAsync(cli, block, variables);
                    break;
                case "http":
                    await RunRequestsAsync(host, cli, block, variables);
                    break;
                case "graphql":
                    await RunGraphQLAsync(host, block);
                    break;
                case "yaml":
                    await ApplyPlanAsync(cli, block);
                    break;
                default:
                    Assert.Fail($"{block}: no runner for '{block.Language}'");
                    break;
            }
        }
    }

    [GeneratedRegex(@"\$([A-Z][A-Z0-9_]*)")]
    private static partial Regex Variable();

    /// <summary>A comment that is prose, not a directive: in parentheses.</summary>
    internal static bool IsProse(string comment) => comment.StartsWith('(') && comment.EndsWith(')');

    /// <summary>Fails a block on a comment that is neither a directive it knows nor prose in parentheses.</summary>
    private static void Unknown(DocBlock block, string directive, string known) =>
        Assert.Fail($"{block}: '# {directive}' isn't a directive ({known}); prose goes in parentheses: '# (…)'");

    private static string Expand(string text, Dictionary<string, string> variables, DocBlock block) =>
        Variable().Replace(text, m => variables.TryGetValue(m.Groups[1].Value, out var value) ? value : throw new InvalidOperationException($"{block}: ${m.Groups[1].Value} isn't set by an earlier line"));

    /// <summary>A line's command and its trailing comment (the directives), split at the first <c>#</c> outside quotes.</summary>
    private static (string Command, string Comment) SplitComment(string line)
    {
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
            {
                return (line[..i].Trim(), line[(i + 1)..].Trim());
            }
        }
        return (line.Trim(), "");
    }

    /// <summary>Splits a command line as a POSIX shell would for these examples: whitespace, single and double quotes.</summary>
    internal static List<string> ShellWords(string line)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        var inWord = false;
        foreach (var c in line)
        {
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                inWord = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (inWord)
                {
                    words.Add(current.ToString());
                    current.Clear();
                    inWord = false;
                }
            }
            else
            {
                current.Append(c);
                inWord = true;
            }
        }
        if (inWord)
        {
            words.Add(current.ToString());
        }
        return words;
    }

    /// <summary>A value of a JSON node by a <c>$.a.b[0].c</c> path.</summary>
    private static JsonNode? Select(JsonNode? node, string path)
    {
        foreach (Match part in PathPart().Matches(path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path))
        {
            node = part.Groups[1].Success ? node?[part.Groups[1].Value] : node?[int.Parse(part.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)];
        }
        return node;
    }

    [GeneratedRegex(@"([A-Za-z_][A-Za-z0-9_]*)|\[(\d+)\]")]
    private static partial Regex PathPart();

    private static async Task RunCommandsAsync(CliSession cli, DocBlock block, Dictionary<string, string> variables)
    {
        foreach (var raw in block.Lines)
        {
            var (command, comment) = SplitComment(raw);
            if (command.Length == 0)
            {
                continue;
            }
            var words = ShellWords(Expand(command, variables, block));
            Assert.True(words.Count > 0 && words[0] == "aronia", $"{block}: an aronia-test sh block runs aronia commands only, not '{command}'");
            var run = await cli.RunAsync([.. words.Skip(1)]);
            var expectedExit = 0;
            foreach (var directive in comment.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (directive.StartsWith("exit ", StringComparison.Ordinal))
                {
                    expectedExit = int.Parse(directive[5..], System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (directive.StartsWith("expect ", StringComparison.Ordinal))
                {
                    Assert.True((run.Out + run.Error).Contains(directive[7..], StringComparison.Ordinal),
                        $"{block}: '{command}' should print '{directive[7..]}'\nstdout: {run.Out}\nstderr: {run.Error}");
                }
                else if (directive.StartsWith("=> ", StringComparison.Ordinal) && directive[3..].Split('=', 2) is [var name, var path])
                {
                    var value = Select(run.Envelope, path.Trim());
                    Assert.True(value is not null, $"{block}: '{command}' has no {path} to keep as ${name}\nstdout: {run.Out}");
                    variables[name.Trim()] = value is JsonValue v && v.TryGetValue<string>(out var text) ? text : value!.ToJsonString();
                }
                else if (!IsProse(directive))
                {
                    Unknown(block, directive, "exit N, expect TEXT, => NAME=$.path");
                }
            }
            Assert.True(run.Exit == expectedExit, $"{block}: '{command}' exited {run.Exit}, not {expectedExit}\nstdout: {run.Out}\nstderr: {run.Error}");
        }
    }

    [GeneratedRegex(@"^(GET|POST|PUT|PATCH|DELETE) (/\S*)$")]
    private static partial Regex RequestLine();

    private static async Task RunRequestsAsync(AroniaTestHost host, CliSession cli, DocBlock block, Dictionary<string, string> variables)
    {
        // The session's token, for Authoring API calls that don't carry one (what `aronia login` stored).
        var token = (string?)(await cli.RunAsync("op", "tokens.create", "--input", """{"name":"docs example","scopes":["content:read","content:write","content:publish","content:delete","admin"]}""")).Ok().Data?["secret"];
        var requests = new List<List<string>>();
        foreach (var line in block.Lines)
        {
            if (RequestLine().IsMatch(line.Trim()))
            {
                requests.Add([]);
            }
            Assert.True(requests.Count > 0 || line.Trim().Length == 0, $"{block}: an http block starts with METHOD /path");
            if (requests.Count > 0)
            {
                requests[^1].Add(line);
            }
        }
        using var http = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri("http://localhost") };
        foreach (var lines in requests)
        {
            var request = RequestLine().Match(lines[0].Trim());
            using var message = new HttpRequestMessage(new HttpMethod(request.Groups[1].Value), Expand(request.Groups[2].Value, variables, block));
            var expected = new List<string>();
            var body = new StringBuilder();
            var inBody = false;
            string? contentType = null;
            foreach (var line in lines.Skip(1))
            {
                var (text, comment) = line.TrimStart().StartsWith('#') ? ("", line.TrimStart()[1..].Trim()) : (line, "");
                if (comment.StartsWith("=> ", StringComparison.Ordinal))
                {
                    expected.Add(comment[3..]);
                }
                else if (comment.Length > 0 && !IsProse(comment))
                {
                    Unknown(block, comment, "=> STATUS [TEXT]");
                }
                else if (!inBody && text.Trim().Length == 0 && comment.Length == 0)
                {
                    inBody = true;
                }
                else if (!inBody && text.IndexOf(':', StringComparison.Ordinal) is > 0 and var colon)
                {
                    var (name, value) = (text[..colon].Trim(), Expand(text[(colon + 1)..].Trim(), variables, block));
                    if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        contentType = value;
                    }
                    else
                    {
                        message.Headers.TryAddWithoutValidation(name, value);
                    }
                }
                else if (inBody && text.Length > 0)
                {
                    body.AppendLine(Expand(text, variables, block));
                }
            }
            if (body.Length > 0)
            {
                message.Content = new StringContent(body.ToString(), Encoding.UTF8);
                message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/json");
            }
            if (message.RequestUri!.OriginalString.StartsWith("/api/authoring/", StringComparison.Ordinal) && message.Headers.Authorization is null)
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            using var response = await http.SendAsync(message, Ct);
            var answer = await response.Content.ReadAsStringAsync(Ct);
            var status = (int)response.StatusCode;
            if (expected.Count == 0)
            {
                Assert.True(status is >= 200 and < 300, $"{block}: {lines[0].Trim()} answered {status}: {answer}");
            }
            foreach (var expectation in expected)
            {
                var (code, contains) = expectation.Split(' ', 2) is [var c, var rest] ? (c, rest) : (expectation, null);
                Assert.True(status.ToString(System.Globalization.CultureInfo.InvariantCulture) == code, $"{block}: {lines[0].Trim()} answered {status}, not {code}: {answer}");
                if (contains is not null)
                {
                    Assert.True(answer.Contains(contains, StringComparison.Ordinal), $"{block}: {lines[0].Trim()}'s answer doesn't contain {contains}: {answer}");
                }
            }
        }
    }

    [GeneratedRegex(@"^=> (\$\S*) = (.+)$")]
    private static partial Regex Expectation();

    private static async Task RunGraphQLAsync(AroniaTestHost host, DocBlock block)
    {
        JsonNode? variables = null;
        var expectations = new List<(string Path, JsonNode? Value)>();
        foreach (var comment in block.Lines.Select(l => l.Trim()).Where(l => l.StartsWith('#')).Select(l => l[1..].Trim()))
        {
            if (comment.StartsWith("variables:", StringComparison.Ordinal))
            {
                variables = JsonNode.Parse(comment["variables:".Length..]);
            }
            else if (Expectation().Match(comment) is { Success: true } expected)
            {
                expectations.Add((expected.Groups[1].Value, JsonNode.Parse(expected.Groups[2].Value)));
            }
            else if (!IsProse(comment))
            {
                Unknown(block, comment, "variables: {…}, => $.path = JSON");
            }
        }
        var document = string.Join('\n', block.Lines.Where(l => !l.TrimStart().StartsWith('#')));
        var request = new JsonObject { ["query"] = document, ["variables"] = variables };
        using var response = await host.Query.PostAsync("graphql", new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json"), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{block}: the GraphQL endpoint answered {(int)response.StatusCode}: {text}");
        var result = JsonNode.Parse(text)!;
        Assert.True(result["errors"] is null, $"{block}: the document has errors: {text}");
        Assert.True(result["data"] is JsonObject { Count: > 0 }, $"{block}: no data: {text}");
        foreach (var (path, value) in expectations)
        {
            Assert.True(JsonNode.DeepEquals(Select(result, path), value), $"{block}: {path} is {Select(result, path)?.ToJsonString() ?? "missing"}, not {value?.ToJsonString()}: {text}");
        }
    }

    private static async Task ApplyPlanAsync(CliSession cli, DocBlock block)
    {
        var file = Path.Combine(cli.Home, $"doc-plan-{block.Line}.yaml");
        await File.WriteAllLinesAsync(file, block.Lines, Ct);
        var run = await cli.RunAsync("apply", file);
        Assert.True(run.Exit == 0, $"{block}: aronia apply failed (exit {run.Exit})\nstdout: {run.Out}\nstderr: {run.Error}");
    }
}
