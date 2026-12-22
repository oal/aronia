using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Aronia.Cli.Codegen;

/// <summary>A trusted document: an operation's name, its text (the operation and the fragments it uses), and its id.</summary>
internal sealed record TrustedDocument(string Operation, string Text, string Id);

/// <summary>
/// The front end's GraphQL documents, extracted for trusted documents (docs/spec/07-frontend.md#codegen): every
/// <c>graphql(`…`)</c>, <c>gql(`…`)</c> or <c>graphql`…`</c> in TypeScript and JavaScript sources (gql.tada's and GraphQL
/// Codegen's style; no <c>${}</c> in them), every <c>graphql("…")</c>/<c>graphql('…')</c> (one whole string literal), and whole <c>.graphql</c>/<c>.gql</c> files. Each named query becomes one
/// document: its own text, then each fragment it spreads (directly or through other fragments) in name order, separated by
/// a blank line; its id is the lowercase hex SHA-256 of that text, which is what the host stores and the client sends.
/// </summary>
internal static class GraphQLDocuments
{
    /// <summary>Extracts and assembles the documents in <paramref name="files"/>, by operation name.</summary>
    public static IReadOnlyList<TrustedDocument> Extract(IEnumerable<string> files, Func<string, string> display)
    {
        var operations = new List<(string Name, string Text, List<string> Spreads, string Where)>();
        var fragments = new Dictionary<string, (string Text, List<string> Spreads, string Where)>(StringComparer.Ordinal);
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            var source = File.ReadAllText(file);
            var graphqlFile = file.EndsWith(".graphql", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".gql", StringComparison.OrdinalIgnoreCase);
            foreach (var (text, offset) in graphqlFile ? [(source, 0)] : Literals(source, display(file)))
            {
                foreach (var definition in Definitions(text, $"{display(file)} ({GraphQLLexer.Position(source, offset)})"))
                {
                    var where = $"{display(file)}";
                    if (definition.Fragment)
                    {
                        if (fragments.TryGetValue(definition.Name, out var known) && known.Text != definition.Text)
                        {
                            throw Problem("duplicateFragment", $"Two different fragments are named '{definition.Name}' ({known.Where} and {where}).", "Rename one: trusted documents name fragments uniquely.");
                        }
                        fragments[definition.Name] = (definition.Text, definition.Spreads, where);
                    }
                    else
                    {
                        operations.Add((definition.Name, definition.Text, definition.Spreads, where));
                    }
                }
            }
        }
        var documents = new List<TrustedDocument>();
        foreach (var group in operations.GroupBy(o => o.Name, StringComparer.Ordinal))
        {
            var distinct = group.Select(g => g.Text).Distinct(StringComparer.Ordinal).ToList();
            if (distinct.Count > 1)
            {
                throw Problem("duplicateOperation", $"Two different operations are named '{group.Key}' ({string.Join(", ", group.Select(g => g.Where).Distinct())}).",
                    "Rename one: the client finds a trusted document by its operation's name.");
            }
            var operation = group.First();
            var used = new SortedSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(operation.Spreads);
            while (pending.Count > 0)
            {
                var name = pending.Pop();
                if (!used.Add(name))
                {
                    continue;
                }
                if (!fragments.TryGetValue(name, out var fragment))
                {
                    throw Problem("missingFragment", $"The operation '{operation.Name}' ({operation.Where}) spreads the fragment '{name}', which no document defines.",
                        "Define the fragment in a file codegen reads (--graphql-documents), or remove the spread.");
                }
                foreach (var inner in fragment.Spreads)
                {
                    pending.Push(inner);
                }
            }
            var text = string.Join("\n\n", [operation.Text, .. used.Select(f => fragments[f].Text)]);
            documents.Add(new TrustedDocument(operation.Name, text, Id(text)));
        }
        return [.. documents.OrderBy(d => d.Operation, StringComparer.Ordinal)];
    }

    /// <summary>The id of a document's text: the lowercase hex SHA-256 of its UTF-8 bytes, as the host computes it.</summary>
    public static string Id(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The trusted-document manifest: <c>{ "&lt;id&gt;": "&lt;text&gt;" }</c> (GraphQL Codegen's persisted documents shape), sorted by id.</summary>
    public static string Manifest(IReadOnlyList<TrustedDocument> documents)
    {
        var manifest = new JsonObject();
        foreach (var document in documents.OrderBy(d => d.Id, StringComparer.Ordinal))
        {
            manifest[document.Id] = document.Text;
        }
        return manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 2 }) + "\n";
    }

    /// <summary>The TypeScript module the client takes (<c>createClient({ documents })</c>): each operation's id and text, by name.</summary>
    public static string Module(IReadOnlyList<TrustedDocument> documents, IReadOnlyList<string> sources)
    {
        var code = new StringBuilder();
        code.Append("// Generated by aronia codegen from the GraphQL documents in ").Append(string.Join(", ", sources)).Append(". Don't edit it by hand.\n");
        code.Append("// The trusted documents (docs/spec/07-frontend.md#codegen): aronia graphql register sends aronia.documents.json to the host,\n");
        code.Append("// and the client sends an operation's id in production (its text in development).\n\n");
        code.Append("import type { TrustedDocuments } from \"@aronia-cms/client\";\n\n");
        code.Append("/** Each named query's trusted document: its id (the SHA-256 of its text) and its text. */\n");
        code.Append("export const documents = {");
        if (documents.Count == 0)
        {
            code.Append("} as const satisfies TrustedDocuments;\n");
            return code.ToString();
        }
        code.Append('\n');
        foreach (var document in documents)
        {
            code.Append("  ").Append(JsonSerializer.Serialize(document.Operation, CliJsonContext.Default.String)).Append(": {\n");
            code.Append("    id: \"").Append(document.Id).Append("\",\n");
            code.Append("    query: ").Append(JsonSerializer.Serialize(document.Text, CliJsonContext.Default.String)).Append(",\n");
            code.Append("  },\n");
        }
        code.Append("} as const satisfies TrustedDocuments;\n");
        return code.ToString();
    }

    private sealed record Definition(string Name, bool Fragment, string Text, List<string> Spreads);

    /// <summary>The executable definitions in a GraphQL text: named queries and fragments, each with its source text and the fragments it spreads.</summary>
    private static List<Definition> Definitions(string text, string where)
    {
        List<GraphQLToken> tokens;
        try
        {
            tokens = GraphQLLexer.Tokenize(text);
        }
        catch (FormatException e)
        {
            throw Problem("badDocument", $"A GraphQL document in {where} doesn't read: {e.Message}", "Fix the document (the host's error would say the same).");
        }
        var definitions = new List<Definition>();
        var i = 0;
        while (i < tokens.Count)
        {
            var start = tokens[i];
            string kind;
            string? name = null;
            if (start.Kind == GraphQLTokenKind.Punctuator && start.Value == "{")
            {
                kind = "query";
            }
            else if (start.Kind == GraphQLTokenKind.Name && start.Value is "query" or "mutation" or "subscription" or "fragment")
            {
                kind = start.Value;
                if (i + 1 < tokens.Count && tokens[i + 1].Kind == GraphQLTokenKind.Name)
                {
                    name = tokens[i + 1].Value;
                }
            }
            else
            {
                throw Problem("badDocument", $"A GraphQL document in {where} has '{start.Value}' where a definition starts ({GraphQLLexer.Position(text, start.Start)}).",
                    "Codegen reads executable documents: queries and fragments.");
            }
            if (kind is "mutation" or "subscription")
            {
                throw Problem("badDocument", $"A GraphQL document in {where} defines a {kind}: the Query API is read-only.", "Changes go through the Authoring API.");
            }
            if (name is null)
            {
                throw Problem("anonymousOperation", $"A query in {where} has no name ({GraphQLLexer.Position(text, start.Start)}).",
                    "Name it (query ArticlePage(…) { … }): the client finds a trusted document by its operation's name.");
            }
            // The definition ends where its selection set does: the first '{' outside parentheses (variable definitions,
            // directive arguments) opens it.
            var parens = 0;
            var braces = 0;
            var spreads = new List<string>();
            var end = -1;
            for (var j = i + 1; j < tokens.Count; j++)
            {
                var token = tokens[j];
                if (token.Kind != GraphQLTokenKind.Punctuator)
                {
                    continue;
                }
                switch (token.Value)
                {
                    case "(":
                        parens++;
                        break;
                    case ")":
                        parens--;
                        break;
                    case "{" when parens == 0:
                        braces++;
                        break;
                    case "}" when parens == 0:
                        braces--;
                        if (braces == 0)
                        {
                            end = j;
                        }
                        break;
                    case "..." when j + 1 < tokens.Count && tokens[j + 1].Kind == GraphQLTokenKind.Name && tokens[j + 1].Value != "on":
                        spreads.Add(tokens[j + 1].Value);
                        break;
                }
                if (end >= 0)
                {
                    break;
                }
            }
            if (end < 0)
            {
                throw Problem("badDocument", $"A GraphQL document in {where} ends before '{name}' does.", "Close its selection set.");
            }
            definitions.Add(new Definition(name, kind == "fragment", text[start.Start..tokens[end].End], spreads));
            i = end + 1;
        }
        return definitions;
    }

    private static readonly Regex Call = new(@"(?<![\w$.])(?:graphql|gql)\s*(?:\(\s*)?`", RegexOptions.CultureInvariant);

    private static readonly Regex StringCall = new(@"(?<![\w$.])(?:graphql|gql)\s*\(\s*([""'])", RegexOptions.CultureInvariant);

    /// <summary>
    /// The GraphQL in a script's <c>graphql(`…`)</c>, <c>gql(`…`)</c> and <c>graphql`…`</c> template literals, and in
    /// <c>graphql("…")</c>/<c>graphql('…')</c> string literals, unescaped, with where each starts.
    /// </summary>
    private static IEnumerable<(string Text, int Offset)> Literals(string source, string where)
    {
        var results = new List<(string, int)>();
        // Calls are looked for outside comments (a doc comment's `graphql` isn't one); offsets stay the source's.
        var code = WithoutComments(source);
        foreach (Match match in Call.Matches(code))
        {
            var i = match.Index + match.Length;
            var text = new StringBuilder();
            while (true)
            {
                if (i >= source.Length)
                {
                    throw Problem("badDocument", $"A template literal in {where} isn't closed ({GraphQLLexer.Position(source, match.Index)}).", "Close it with a backtick.");
                }
                var c = source[i++];
                if (c == '`')
                {
                    break;
                }
                if (c == '$' && i < source.Length && source[i] == '{')
                {
                    throw Problem("interpolatedDocument", $"A GraphQL document in {where} has a ${{}} in it ({GraphQLLexer.Position(source, i - 1)}): it can't be extracted.",
                        "Compose documents with fragments (gql.tada's graphql(text, [Fragment])) instead of interpolation.");
                }
                if (c == '\\' && i < source.Length)
                {
                    i = Escape(source, i, text);
                    continue;
                }
                text.Append(c);
            }
            results.Add((text.ToString(), match.Index));
        }
        foreach (Match match in StringCall.Matches(code))
        {
            // A string literal's contents are blanked in the code, so its text is read from the source.
            var quote = match.Groups[1].Value[0];
            var i = match.Index + match.Length;
            var text = new StringBuilder();
            while (true)
            {
                if (i >= source.Length || source[i] is '\n' or '\r')
                {
                    throw Problem("badDocument", $"A string literal in {where} isn't closed ({GraphQLLexer.Position(source, match.Index)}).", $"Close it with {quote}.");
                }
                var c = source[i++];
                if (c == quote)
                {
                    break;
                }
                if (c == '\\' && i < source.Length)
                {
                    i = Escape(source, i, text);
                    continue;
                }
                text.Append(c);
            }
            // Only the whole argument is a document: graphql("…" + x) or a concatenation can't be extracted.
            var next = i;
            while (next < code.Length && char.IsWhiteSpace(code[next]))
            {
                next++;
            }
            if (next < code.Length && code[next] is not (')' or ','))
            {
                throw Problem("interpolatedDocument", $"A GraphQL document in {where} is built from parts ({GraphQLLexer.Position(source, match.Index)}): it can't be extracted.",
                    "Write the document as one literal, and compose with fragments (gql.tada's graphql(text, [Fragment])).");
            }
            results.Add((text.ToString(), match.Index));
        }
        return results.OrderBy(r => r.Item2);
    }

    /// <summary>Appends the character a JavaScript escape at <paramref name="i"/> (just after the backslash) stands for; returns where reading goes on.</summary>
    private static int Escape(string source, int i, StringBuilder text)
    {
        var escaped = source[i++];
        switch (escaped)
        {
            case 'n': text.Append('\n'); break;
            case 't': text.Append('\t'); break;
            case 'r': text.Append('\r'); break;
            case 'b': text.Append('\b'); break;
            case 'f': text.Append('\f'); break;
            case 'v': text.Append('\v'); break;
            case '0' when i >= source.Length || !char.IsAsciiDigit(source[i]): text.Append('\0'); break;
            case '\r':
                // A line continuation: nothing (\r\n counts as one).
                if (i < source.Length && source[i] == '\n')
                {
                    i++;
                }
                break;
            case '\n': break;
            case 'x' when i + 2 <= source.Length && int.TryParse(source.AsSpan(i, 2), System.Globalization.NumberStyles.HexNumber, null, out var x):
                text.Append((char)x);
                i += 2;
                break;
            case 'u' when i < source.Length && source[i] == '{':
            {
                var close = source.IndexOf('}', i);
                if (close > i && int.TryParse(source.AsSpan(i + 1, close - i - 1), System.Globalization.NumberStyles.HexNumber, null, out var code) && code <= 0x10FFFF)
                {
                    text.Append(char.ConvertFromUtf32(code));
                    i = close + 1;
                }
                else
                {
                    text.Append('u');
                }
                break;
            }
            case 'u' when i + 4 <= source.Length && int.TryParse(source.AsSpan(i, 4), System.Globalization.NumberStyles.HexNumber, null, out var u):
                text.Append((char)u);
                i += 4;
                break;
            default: text.Append(escaped); break;
        }
        return i;
    }

    /// <summary>
    /// The script with its comments and its quoted strings' contents blanked out (newlines kept, so offsets and positions
    /// stay), reading template literals (with their <c>${}</c> parts) so a comment marker inside one isn't taken for a comment.
    /// </summary>
    internal static string WithoutComments(string source)
    {
        var text = source.ToCharArray();
        var templates = new Stack<int>(); // brace depth of the ${} each open template literal is waiting to close
        var depth = 0;
        var i = 0;
        void Blank(int from, int to)
        {
            for (var k = from; k < to && k < text.Length; k++)
            {
                if (text[k] is not ('\n' or '\r'))
                {
                    text[k] = ' ';
                }
            }
        }
        void Template()
        {
            // Inside a template literal, from just after its backtick (or a ${}'s closing brace).
            while (i < source.Length)
            {
                var c = source[i++];
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '`')
                {
                    return;
                }
                else if (c == '$' && i < source.Length && source[i] == '{')
                {
                    i++;
                    templates.Push(depth);
                    return;
                }
            }
        }
        while (i < source.Length)
        {
            var c = source[i];
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                var end = source.IndexOf('\n', i);
                end = end < 0 ? source.Length : end;
                Blank(i, end);
                i = end;
            }
            else if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? source.Length : end + 2;
                Blank(i, end);
                i = end;
            }
            else if (c is '"' or '\'')
            {
                // A string's contents are blanked too: a URL ending in graphql` isn't a call.
                var start = ++i;
                while (i < source.Length && source[i] != c && source[i] != '\n')
                {
                    i += source[i] == '\\' ? 2 : 1;
                }
                Blank(start, i);
                i++;
            }
            else if (c == '`')
            {
                i++;
                Template();
            }
            else if (c == '{')
            {
                depth++;
                i++;
            }
            else if (c == '}')
            {
                i++;
                if (templates.Count > 0 && templates.Peek() == depth)
                {
                    templates.Pop();
                    Template();
                }
                else
                {
                    depth--;
                }
            }
            else
            {
                i++;
            }
        }
        return new string(text);
    }

    /// <summary>The files a glob matches (<c>**</c>, <c>*</c>, <c>?</c>, <c>{a,b}</c>), relative to <paramref name="baseDirectory"/>; node_modules, dist and dot folders are skipped, as are generated <c>*.gen.*</c> files.</summary>
    public static IReadOnlyList<string> Glob(string baseDirectory, string pattern)
    {
        var normalized = pattern.Replace('\\', '/');
        var full = Path.IsPathRooted(normalized) ? normalized : Path.GetFullPath(Path.Combine(baseDirectory, normalized)).Replace('\\', '/');
        var firstWild = full.IndexOfAny(['*', '?', '{', '[']);
        if (firstWild < 0)
        {
            return File.Exists(full) ? [full] : [];
        }
        var root = full[..(full.LastIndexOf('/', firstWild) + 1)];
        if (!Directory.Exists(root))
        {
            return [];
        }
        var regex = new Regex("^" + GlobRegex(full[root.Length..]) + @"\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        var matches = new List<string>();
        var stack = new Stack<string>([root.TrimEnd('/')]);
        while (stack.Count > 0)
        {
            var directory = stack.Pop();
            foreach (var sub in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(sub);
                if (name is not ("node_modules" or "dist") && !name.StartsWith('.'))
                {
                    stack.Push(sub);
                }
            }
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var relative = file.Replace('\\', '/')[root.Length..];
                if (!Path.GetFileName(file).Contains(".gen.", StringComparison.Ordinal) && regex.IsMatch(relative))
                {
                    matches.Add(file);
                }
            }
        }
        return [.. matches.Order(StringComparer.Ordinal)];
    }

    private static string GlobRegex(string glob)
    {
        var regex = new StringBuilder();
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            switch (c)
            {
                case '*' when i + 1 < glob.Length && glob[i + 1] == '*':
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        regex.Append("(?:.*/)?");
                    }
                    else
                    {
                        regex.Append(".*");
                    }
                    break;
                case '*':
                    regex.Append("[^/]*");
                    break;
                case '?':
                    regex.Append("[^/]");
                    break;
                case '{':
                    regex.Append("(?:");
                    break;
                case '}':
                    regex.Append(')');
                    break;
                case ',':
                    regex.Append('|');
                    break;
                default:
                    regex.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
        return regex.ToString();
    }

    private static CliProblemException Problem(string reason, string message, string hint) => new(new CliProblem("usage", reason, message, Hint: hint));
}
