using System.Text;
using System.Text.Json.Nodes;

namespace Aronia.Cli.Plans;

/// <summary>
/// A YAML plan's text split at its steps, item by item, so <c>aronia export --into</c> writes a step whose content didn't
/// change back exactly as it was (its comments, flow style and quoting) and only writes again the steps that did. Each
/// item carries the comment and blank lines before it. <see cref="Split"/> returns null for text it can't split
/// safely (no block list under a top-level <c>steps:</c>, or an item that doesn't read back as the parsed step), and the
/// caller writes the whole plan instead.
/// </summary>
internal sealed class PlanText
{
    private readonly string _before;
    private readonly string _after;
    private readonly int _indent;
    private readonly List<(string Leading, string Body)> _items;
    private readonly JsonArray _steps;

    private PlanText(string before, string after, int indent, List<(string, string)> items, JsonArray steps)
    {
        _before = before;
        _after = after;
        _indent = indent;
        _items = items;
        _steps = steps;
    }

    public static PlanText? Split(string text, JsonArray steps, string location)
    {
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        // Every line is kept with its line break; a file without a final one gets one.
        var lines = (text.EndsWith('\n') ? text[..^1] : text).Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith("steps:", StringComparison.Ordinal) && IsBlankOrComment(l["steps:".Length..]));
        if (start < 0)
        {
            return null;
        }
        var first = start + 1;
        while (first < lines.Length && IsBlankOrComment(lines[first]))
        {
            first++;
        }
        if (first == lines.Length || !IsItem(lines[first], Spaces(lines[first])))
        {
            return null;
        }
        var indent = Spaces(lines[first]);
        var end = first;
        while (end < lines.Length && (IsBlankOrComment(lines[end]) || Spaces(lines[end]) > indent || IsItem(lines[end], indent)))
        {
            end++;
        }
        var starts = Enumerable.Range(first, end - first).Where(i => IsItem(lines[i], indent)).ToList();
        if (starts.Count != steps.Count)
        {
            return null;
        }

        var items = new List<(string, string)>();
        var leading = string.Join("", lines[(start + 1)..first].Select(l => l + "\n"));
        for (var m = 0; m < starts.Count; m++)
        {
            var stop = m + 1 < starts.Count ? starts[m + 1] : end;
            // Blank lines and comments at the items' indentation (or less) at the end belong to what follows.
            var bodyEnd = stop;
            while (bodyEnd > starts[m] + 1 && (lines[bodyEnd - 1].Trim().Length == 0 || (IsBlankOrComment(lines[bodyEnd - 1]) && Spaces(lines[bodyEnd - 1]) <= indent)))
            {
                bodyEnd--;
            }
            var body = string.Join("", lines[starts[m]..bodyEnd].Select(l => l + "\n"));
            JsonNode? parsed;
            try
            {
                parsed = (Yaml.Parse("steps:\n" + body, location) as JsonObject)?["steps"] is JsonArray { Count: 1 } one ? one[0] : null;
            }
            catch (CliProblemException)
            {
                return null;
            }
            if (!JsonNode.DeepEquals(parsed, steps[m]))
            {
                return null;
            }
            items.Add((leading, body));
            leading = string.Join("", lines[bodyEnd..stop].Select(l => l + "\n"));
        }
        var before = string.Join("", lines[..(start + 1)].Select(l => l + "\n"));
        var after = leading + string.Join("", lines[end..].Select(l => l + "\n"));
        return new PlanText(before, after, indent, items, steps);
    }

    /// <summary>
    /// The plan with these steps, each with the index of the step it stands for in the original (or null for a new one):
    /// an unchanged step as it was written, a changed one written again under the comments that came before it.
    /// </summary>
    public string Write(IEnumerable<(JsonObject Step, int? Original)> steps, out bool droppedComments)
    {
        droppedComments = false;
        var list = steps.ToList();
        var text = new StringBuilder(_before);
        if (list.Count == 0)
        {
            // A bare "steps:" is null, which applying refuses.
            text.Insert(_before.LastIndexOf('\n', _before.Length - 2) + 1 + "steps:".Length, " []");
            droppedComments = _items.Exists(i => HasComment(i.Leading) || HasComment(i.Body));
        }
        foreach (var (step, original) in list)
        {
            if (original is { } m)
            {
                text.Append(_items[m].Leading);
                if (JsonNode.DeepEquals(step, _steps[m]))
                {
                    text.Append(_items[m].Body);
                    continue;
                }
                droppedComments |= HasComment(_items[m].Body);
            }
            var pad = new string(' ', _indent);
            foreach (var line in YamlWriter.Write(new JsonArray(step.DeepClone())).TrimEnd('\n').Split('\n'))
            {
                text.Append(line.Length == 0 ? "" : pad + line).Append('\n');
            }
        }
        return text.Append(_after).ToString();
    }

    private static int Spaces(string line) => line.Length - line.TrimStart(' ').Length;

    private static bool IsBlankOrComment(string line) => line.Trim().Length == 0 || line.TrimStart().StartsWith('#');

    private static bool IsItem(string line, int indent) =>
        Spaces(line) == indent && line.Length > indent && line[indent] == '-' && (line.Length == indent + 1 || line[indent + 1] == ' ');

    /// <summary>Whether a step's text has a comment line outside its literal blocks (<c>|</c>, <c>&gt;</c>).</summary>
    private static bool HasComment(string body)
    {
        var literal = -1;
        foreach (var line in body.Split('\n'))
        {
            if (line.Trim().Length == 0)
            {
                continue;
            }
            var spaces = Spaces(line);
            if (literal >= 0 && spaces > literal)
            {
                continue;
            }
            literal = -1;
            var trimmed = line.TrimEnd();
            if (trimmed.TrimStart().StartsWith('#'))
            {
                return true;
            }
            if (trimmed.EndsWith('|') || trimmed.EndsWith("|-", StringComparison.Ordinal) || trimmed.EndsWith("|+", StringComparison.Ordinal)
                || trimmed.EndsWith('>') || trimmed.EndsWith(">-", StringComparison.Ordinal) || trimmed.EndsWith(">+", StringComparison.Ordinal))
            {
                literal = spaces;
            }
        }
        return false;
    }
}
