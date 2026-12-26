using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Aronia.Cli.Plans;

/// <summary>
/// The YAML plan files need, read into JSON (docs/spec/08-agents.md#plans), with no reflection so the CLI stays
/// trim-safe: block mappings and sequences by indentation, flow mappings and sequences (<c>{ a: b }</c>, <c>[a, b]</c>),
/// plain, single- and double-quoted scalars, literal (<c>|</c>) and folded (<c>&gt;</c>) block scalars with
/// <c>-</c>/<c>+</c> chomping, comments, and one document (a leading <c>---</c>). Plain scalars resolve as YAML 1.2's core
/// schema does: <c>null</c>/<c>~</c>, <c>true</c>/<c>false</c>, integers and floats; everything else is a string (so
/// <c>2027-03-01</c> stays text; <c>0x1F</c> and <c>0o17</c> are integers). Double-quoted strings take every YAML escape.
/// Anchors, aliases, tags, multi-line plain and quoted scalars, tab indentation, a second document and nesting deeper
/// than <see cref="MaxDepth"/> are refused with the line named.
/// </summary>
internal static partial class Yaml
{
    [GeneratedRegex(@"^[-+]?[0-9]+\z")]
    private static partial Regex Integer();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?\z")]
    private static partial Regex Float();

    /// <summary>How deep collections may nest (a plan's deepest rich text needs far less).</summary>
    public const int MaxDepth = 128;

    public static JsonNode? Parse(string text, string location)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select((l, i) => new Line(l, i + 1)).ToList();
        var reader = new Reader(lines, location);
        reader.SkipBlank();
        if (reader.Peek is { } first && first.Content.TrimEnd() == "---")
        {
            reader.Next();
        }
        reader.SkipBlank();
        if (reader.Peek is null)
        {
            return null;
        }
        var node = reader.Block(reader.Peek.Indent);
        reader.SkipBlank();
        if (reader.Peek is { } end && end.Content.TrimEnd() is "---" or "...")
        {
            var marker = end.Content.TrimEnd();
            reader.Next();
            reader.SkipBlank();
            if (reader.Peek is { } second)
            {
                throw reader.Error(second, marker == "---"
                    ? "A second YAML document starts at '---'; a plan file holds one document."
                    : "Content after the document's end ('...'); a plan file holds one document.");
            }
        }
        else if (reader.Peek is { } extra)
        {
            throw reader.Error(extra, "Unexpected content after the document (check the indentation).");
        }
        return node;
    }

    private sealed record Line(string Raw, int Number)
    {
        public int Indent { get; } = Raw.Length - Raw.TrimStart(' ').Length;

        public string Content => Raw[Indent..];

        public bool IsBlank => Content.TrimStart(' ', '\t') is var rest && (rest.Length == 0 || rest.StartsWith('#'));

        public bool IsDocumentMarker => Indent == 0 && Content.TrimEnd() is "---" or "...";
    }

    private sealed class Reader(List<Line> lines, string location)
    {
        private int _index;
        private int _depth;

        public Line? Peek => _index < lines.Count ? lines[_index] : null;

        public void Next() => _index++;

        public void SkipBlank()
        {
            while (Peek is { IsBlank: true })
            {
                _index++;
            }
        }

        public CliProblemException Error(Line line, string message) =>
            new(new CliProblem("usage", "badPlan", $"{location}:{line.Number}: {message}",
                Hint: "Plan files are YAML (block and flow mappings and lists, quoted and plain scalars, | and > blocks) or JSON."));

        /// <summary>A block node starting at the current line, indented by <paramref name="indent"/>.</summary>
        public JsonNode? Block(int indent)
        {
            SkipBlank();
            var line = Peek!;
            CheckIndent(line);
            Enter(line);
            try
            {
                if (line.Content.StartsWith("- ", StringComparison.Ordinal) || line.Content == "-")
                {
                    return Sequence(line.Indent);
                }
                if (KeyOf(line) is not null)
                {
                    return Mapping(line.Indent);
                }
                Next();
                return Scalar(line, line.Content, line.Indent);
            }
            finally
            {
                _depth--;
            }
        }

        private void Enter(Line line)
        {
            if (++_depth > MaxDepth)
            {
                throw new CliProblemException(new CliProblem("usage", "badPlan", $"{location}:{line.Number}: Collections nest deeper than {MaxDepth} levels.",
                    Hint: "Plan files nest mappings and lists at most that deep; split the value, or reference a file."));
            }
        }

        /// <summary>Tabs never indent YAML.</summary>
        private void CheckIndent(Line line)
        {
            if (line.Content.StartsWith('\t'))
            {
                throw Error(line, "A tab indents this line; YAML indents with spaces only.");
            }
        }

        private CliProblemException TooDeep(Line line) =>
            Error(line, "This line is indented more than the line before it. A value that goes on over several lines needs | or > (plain and quoted values stay on one line in plan files).");

        private JsonArray Sequence(int indent)
        {
            var array = new JsonArray();
            while (true)
            {
                SkipBlank();
                if (Peek is { } tabbed)
                {
                    CheckIndent(tabbed);
                }
                if (Peek is not { } line || line.IsDocumentMarker || line.Indent != indent || !(line.Content.StartsWith("- ", StringComparison.Ordinal) || line.Content == "-"))
                {
                    if (Peek is { IsDocumentMarker: false } deeper && deeper.Indent > indent)
                    {
                        throw TooDeep(deeper);
                    }
                    return array;
                }
                var rest = line.Content.Length > 1 ? line.Content[2..] : "";
                var restTrimmed = rest.TrimStart(' ');
                if (restTrimmed.Length == 0 || restTrimmed.StartsWith('#'))
                {
                    Next();
                    SkipBlank();
                    array.Add((JsonNode?)(Peek is { } child && child.Indent > indent ? Block(child.Indent) : null));
                    continue;
                }
                // "- key: value" starts a mapping whose keys sit at the column after "- ".
                var column = indent + 2 + (rest.Length - restTrimmed.Length);
                // "- key: value" and "- - item" start a collection at that column.
                if (KeyOf(new Line(restTrimmed, line.Number)) is not null || restTrimmed.StartsWith("- ", StringComparison.Ordinal) || restTrimmed == "-")
                {
                    lines[_index] = new Line(new string(' ', column) + restTrimmed, line.Number);
                    array.Add(Block(column));
                    continue;
                }
                Next();
                // A block scalar's lines are indented more than the "-" (not the text after it).
                array.Add((JsonNode?)Scalar(line, restTrimmed, indent));
            }
        }

        private JsonObject Mapping(int indent)
        {
            var obj = new JsonObject();
            while (true)
            {
                SkipBlank();
                if (Peek is { } tabbed)
                {
                    CheckIndent(tabbed);
                }
                if (Peek is not { } line || line.IsDocumentMarker || line.Indent != indent)
                {
                    if (Peek is { IsDocumentMarker: false } deeper && deeper.Indent > indent)
                    {
                        throw TooDeep(deeper);
                    }
                    return obj;
                }
                var key = KeyOf(line) ?? throw Error(line, "Expected 'key: value'.");
                var name = key.Name;
                if (obj.ContainsKey(name))
                {
                    throw Error(line, $"The key '{name}' appears twice.");
                }
                var rest = line.Content[key.End..].TrimStart(' ');
                Next();
                if (rest.Length == 0 || rest.StartsWith('#'))
                {
                    SkipBlank();
                    if (Peek is { } child && (child.Indent > indent || (child.Indent == indent && child.Content.StartsWith("- ", StringComparison.Ordinal))))
                    {
                        obj[name] = Block(child.Indent);
                    }
                    else
                    {
                        obj[name] = null;
                    }
                    continue;
                }
                obj[name] = Scalar(line, rest, indent);
            }
        }

        /// <summary>A value on a line: a flow collection, a block scalar header, or a scalar.</summary>
        private JsonNode? Scalar(Line line, string text, int indent)
        {
            if (text.StartsWith('|') || text.StartsWith('>'))
            {
                return BlockScalar(line, text, indent);
            }
            if (text.StartsWith('&') || text.StartsWith('*') || text.StartsWith('!'))
            {
                throw Error(line, "Anchors, aliases and tags aren't supported in plan files.");
            }
            var position = 0;
            var value = Flow(line, text, ref position);
            var tail = text[position..].TrimStart(' ');
            if (tail.Length > 0 && !tail.StartsWith('#'))
            {
                throw Error(line, $"Unexpected '{tail}' after the value.");
            }
            return value;
        }

        private JsonNode? BlockScalar(Line header, string text, int indent)
        {
            var folded = text[0] == '>';
            var chomp = text.Length > 1 && text[1] is '-' or '+' ? text[1] : ' ';
            var lines2 = new List<string>();
            int? contentIndent = null;
            while (Peek is { } line && (line.Content.Length == 0 || line.Indent > indent))
            {
                if (line.Content.Length > 0)
                {
                    contentIndent ??= line.Indent;
                    if (line.Indent < contentIndent)
                    {
                        break;
                    }
                }
                lines2.Add(line.Content.Length == 0 ? "" : line.Raw[(contentIndent ?? line.Indent)..]);
                Next();
            }
            var trailing = 0;
            while (lines2.Count > 0 && lines2[^1].Length == 0)
            {
                lines2.RemoveAt(lines2.Count - 1);
                trailing++;
            }
            string body;
            if (folded)
            {
                // YAML folding: a line break between two text lines becomes a space; n empty lines between them
                // become n line breaks (and no space); breaks around more-indented lines stay as they are.
                var sb = new StringBuilder();
                var i = 0;
                while (i < lines2.Count && lines2[i].Length == 0)
                {
                    sb.Append('\n');
                    i++;
                }
                if (i < lines2.Count)
                {
                    sb.Append(lines2[i]);
                }
                for (i++; i < lines2.Count;)
                {
                    var empties = 0;
                    while (i < lines2.Count && lines2[i].Length == 0)
                    {
                        empties++;
                        i++;
                    }
                    var previous = lines2[i - empties - 1];
                    var next = lines2[i];
                    var moreIndented = previous.StartsWith(' ') || previous.StartsWith('\t') || next.StartsWith(' ') || next.StartsWith('\t');
                    sb.Append(moreIndented ? "\n" + new string('\n', empties) : empties == 0 ? " " : new string('\n', empties));
                    sb.Append(next);
                    i++;
                }
                body = sb.ToString();
            }
            else
            {
                body = string.Join('\n', lines2);
            }
            if (lines2.Count == 0)
            {
                return "";
            }
            return chomp switch
            {
                '-' => body,
                '+' => body + "\n" + new string('\n', trailing),
                _ => body + "\n",
            };
        }

        private JsonNode? Flow(Line line, string text, ref int position)
        {
            SkipSpaces(text, ref position);
            if (position >= text.Length)
            {
                return null;
            }
            switch (text[position])
            {
                case '{':
                {
                    position++;
                    Enter(line);
                    var obj = new JsonObject();
                    while (true)
                    {
                        SkipSpaces(text, ref position);
                        if (position >= text.Length)
                        {
                            throw Error(line, "An unclosed '{' (flow mappings stay on one line in plan files). A plan written as JSON goes in a .json file.");
                        }
                        if (text[position] == '}')
                        {
                            position++;
                            _depth--;
                            return obj;
                        }
                        var key = FlowScalarText(line, text, ref position, ":,}");
                        if (obj.ContainsKey(key))
                        {
                            throw Error(line, $"The key '{key}' appears twice.");
                        }
                        SkipSpaces(text, ref position);
                        JsonNode? value = null;
                        if (position < text.Length && text[position] == ':')
                        {
                            position++;
                            value = Flow(line, text, ref position);
                        }
                        obj[key] = value;
                        SkipSpaces(text, ref position);
                        if (position < text.Length && text[position] == ',')
                        {
                            position++;
                        }
                    }
                }
                case '[':
                {
                    position++;
                    Enter(line);
                    var array = new JsonArray();
                    while (true)
                    {
                        SkipSpaces(text, ref position);
                        if (position >= text.Length)
                        {
                            throw Error(line, "An unclosed '[' (flow lists stay on one line in plan files).");
                        }
                        if (text[position] == ']')
                        {
                            position++;
                            _depth--;
                            return array;
                        }
                        array.Add((JsonNode?)Flow(line, text, ref position));
                        SkipSpaces(text, ref position);
                        if (position < text.Length && text[position] == ',')
                        {
                            position++;
                        }
                    }
                }
                case '"' or '\'':
                    return JsonValue.Create(Quoted(line, text, ref position));
                default:
                {
                    var stop = InFlow(text, position) ? ",]}" : "";
                    var start = position;
                    var plain = PlainText(text, ref position, stop);
                    if (plain.Length == 0)
                    {
                        throw Error(line, $"Expected a value at '{text[start..]}'.");
                    }
                    var resolved = Resolve(plain);
                    // Neither JSON nor what reads a plan has an infinity, which 1e999 reads as.
                    if (resolved is JsonValue number && number.TryGetValue<double>(out var real) && !double.IsFinite(real))
                    {
                        throw Error(line, $"'{plain}' is too large a number.");
                    }
                    return resolved;
                }
            }
        }

        /// <summary>Whether the position is inside a flow collection (a plain scalar there stops at , ] and }).</summary>
        private static bool InFlow(string text, int position)
        {
            var depth = 0;
            for (var i = 0; i < position; i++)
            {
                depth += text[i] switch { '{' or '[' => 1, '}' or ']' => -1, _ => 0 };
            }
            return depth > 0;
        }

        private string FlowScalarText(Line line, string text, ref int position, string stops)
        {
            SkipSpaces(text, ref position);
            if (position < text.Length && text[position] is '"' or '\'')
            {
                return Quoted(line, text, ref position);
            }
            return PlainText(text, ref position, stops);
        }

        private static string PlainText(string text, ref int position, string stops)
        {
            var start = position;
            while (position < text.Length)
            {
                var c = text[position];
                if (stops.Contains(c, StringComparison.Ordinal))
                {
                    // In a flow mapping a key ends at ": " or ":" followed by the end; elsewhere ':' is text.
                    if (c != ':' || position + 1 >= text.Length || text[position + 1] == ' ')
                    {
                        break;
                    }
                }
                if (c == '#' && position > start && text[position - 1] == ' ')
                {
                    break;
                }
                position++;
            }
            return text[start..position].Trim();
        }

        private string Quoted(Line line, string text, ref int position)
        {
            var quote = text[position++];
            var sb = new StringBuilder();
            while (true)
            {
                if (position >= text.Length)
                {
                    throw Error(line, "An unclosed quoted string (quoted strings stay on one line in plan files; use | for long text).");
                }
                var c = text[position++];
                if (quote == '\'' && c == '\'')
                {
                    if (position < text.Length && text[position] == '\'')
                    {
                        sb.Append('\'');
                        position++;
                        continue;
                    }
                    return sb.ToString();
                }
                if (quote == '"' && c == '"')
                {
                    return sb.ToString();
                }
                if (quote == '"' && c == '\\')
                {
                    if (position >= text.Length)
                    {
                        throw Error(line, "A '\\' at the end of a double-quoted string (quoted strings stay on one line in plan files).");
                    }
                    var e = text[position++];
                    switch (e)
                    {
                        case '0': sb.Append('\0'); break;
                        case 'a': sb.Append('\a'); break;
                        case 'b': sb.Append('\b'); break;
                        case 't' or '\t': sb.Append('\t'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'v': sb.Append('\v'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'r': sb.Append('\r'); break;
                        case 'e': sb.Append('\u001b'); break;
                        case ' ': sb.Append(' '); break;
                        case '"': sb.Append('"'); break;
                        case '/': sb.Append('/'); break;
                        case '\\': sb.Append('\\'); break;
                        case 'N': sb.Append('\u0085'); break;
                        case '_': sb.Append('\u00a0'); break;
                        case 'L': sb.Append('\u2028'); break;
                        case 'P': sb.Append('\u2029'); break;
                        case 'x': sb.Append(Hex(line, text, ref position, 2)); break;
                        case 'u': sb.Append(Hex(line, text, ref position, 4)); break;
                        case 'U': sb.Append(Hex(line, text, ref position, 8)); break;
                        default: throw Error(line, $"'\\{e}' isn't a YAML escape (\\0 \\a \\b \\t \\n \\v \\f \\r \\e \\\" \\/ \\\\ \\N \\_ \\L \\P \\xXX \\uXXXX \\UXXXXXXXX).");
                    }
                    continue;
                }
                sb.Append(c);
            }
        }

        /// <summary>The character a <c>\\x</c>, <c>\\u</c> or <c>\\U</c> escape names (<paramref name="digits"/> hex digits).</summary>
        private string Hex(Line line, string text, ref int position, int digits)
        {
            if (position + digits > text.Length || !int.TryParse(text.AsSpan(position, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
                || text.AsSpan(position, digits).ContainsAnyExcept("0123456789abcdefABCDEF"))
            {
                throw Error(line, $"An escape needs {digits} hex digits here.");
            }
            position += digits;
            if (digits == 4)
            {
                return ((char)code).ToString();
            }
            if ((uint)code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF)
            {
                throw Error(line, $"\\U{code:X8} isn't a Unicode code point.");
            }
            return char.ConvertFromUtf32(code);
        }

        private static void SkipSpaces(string text, ref int position)
        {
            while (position < text.Length && text[position] == ' ')
            {
                position++;
            }
        }

        /// <summary>A block mapping key at the start of the line's content: plain or quoted, followed by ':' and a space or the end.</summary>
        private (string Name, int End)? KeyOf(Line line)
        {
            var content = line.Content;
            if (content.Length == 0 || content[0] is '[' or '{' or '#' or '|' or '>')
            {
                return null;
            }
            if (content[0] is '"' or '\'')
            {
                var close = ClosingQuote(content);
                if (close > 0 && close + 1 < content.Length && content[close + 1] == ':' && (close + 2 == content.Length || content[close + 2] == ' '))
                {
                    var position = 0;
                    return (Quoted(line, content, ref position), close + 2);
                }
                return null;
            }
            for (var i = 0; i < content.Length; i++)
            {
                if (content[i] == ':' && (i + 1 == content.Length || content[i + 1] == ' '))
                {
                    return i == 0 ? null : (content[..i].TrimEnd(), i + 1);
                }
                if (content[i] == '#' && i > 0 && content[i - 1] == ' ')
                {
                    return null;
                }
            }
            return null;
        }

        /// <summary>Where the quoted text the content starts with ends (<c>\"</c> and <c>\\</c> in double quotes, <c>''</c> in single ones don't end it), or -1.</summary>
        private static int ClosingQuote(string content)
        {
            var quote = content[0];
            for (var i = 1; i < content.Length; i++)
            {
                if (quote == '"' && content[i] == '\\')
                {
                    i++;
                }
                else if (content[i] == quote)
                {
                    if (quote != '\'' || i + 1 >= content.Length || content[i + 1] != '\'')
                    {
                        return i;
                    }
                    i++;
                }
            }
            return -1;
        }

        private static JsonNode? Resolve(string plain)
        {
            switch (plain)
            {
                case "null" or "Null" or "NULL" or "~":
                    return null;
                case "true" or "True" or "TRUE":
                    return true;
                case "false" or "False" or "FALSE":
                    return false;
            }
            if (Integer().IsMatch(plain)
                && long.TryParse(plain, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
            {
                return integer is >= int.MinValue and <= int.MaxValue ? JsonValue.Create((int)integer) : JsonValue.Create(integer);
            }
            if (plain.Length > 2 && plain[0] == '0' && plain[1] is 'x' or 'o'
                && long.TryParse(plain[2..], plain[1] == 'x' ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var based)
                && plain[2..].All(c => plain[1] == 'x' ? char.IsAsciiHexDigit(c) : c is >= '0' and <= '7'))
            {
                if (plain[1] == 'o')
                {
                    based = Convert.ToInt64(plain[2..], 8);
                }
                return based is >= int.MinValue and <= int.MaxValue ? JsonValue.Create((int)based) : JsonValue.Create(based);
            }
            if (Float().IsMatch(plain)
                && double.TryParse(plain, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                return number;
            }
            return plain;
        }
    }
}
