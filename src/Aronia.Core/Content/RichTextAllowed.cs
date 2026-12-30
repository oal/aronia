using System.Text.Json.Nodes;

#if ARONIA_CLI
namespace Aronia.Cli.Content;
#else
namespace Aronia.Content;
#endif

/// <summary>The walk for the nodes and marks a rich-text field allows, sharing what validation refuses and export compares.</summary>
internal static class RichTextAllowed
{
    /// <summary>The nodes that come with their parents, whatever a field allows.</summary>
    private static readonly HashSet<string> ImpliedNodes = ["text", "listItem", "tableRow", "tableHeader", "tableCell", "component"];

    /// <summary>
    /// The first node or mark in a document that the field doesn't allow, with its pointer from <paramref name="basePath"/>,
    /// or null. Component nodes aren't looked at: which types a field takes is <c>FieldValues.DisallowedComponent</c>'s.
    /// </summary>
    public static (string Path, string Message)? FindDisallowed(JsonNode? doc, IReadOnlyList<string> nodes, IReadOnlyList<string> marks, string basePath)
    {
        if (Allowed(doc))
        {
            return null;
        }
        // Something isn't allowed: the same walk with pointers finds it.
        return Walk(doc, basePath);

        bool AllowedNode(string type) => type == "doc" || ImpliedNodes.Contains(type) || nodes.Contains(type);

        bool Allowed(JsonNode? node)
        {
            if (node is not JsonObject obj)
            {
                return true;
            }
            if ((string?)obj["type"] is { } type && !AllowedNode(type))
            {
                return false;
            }
            if (obj["marks"] is JsonArray allowedMarks)
            {
                for (var i = 0; i < allowedMarks.Count; i++)
                {
                    if ((string?)allowedMarks[i]?["type"] is { } mark && !marks.Contains(mark))
                    {
                        return false;
                    }
                }
            }
            if (obj["content"] is JsonArray content)
            {
                for (var i = 0; i < content.Count; i++)
                {
                    if (!Allowed(content[i]))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        (string Path, string Message)? Walk(JsonNode? node, string path)
        {
            if (node is not JsonObject obj)
            {
                return null;
            }
            if ((string?)obj["type"] is { } type && !AllowedNode(type))
            {
                return (path, $"can't contain '{type}' nodes; the field allows {(nodes.Count == 0 ? "no block nodes" : string.Join(", ", nodes))}");
            }
            if (obj["marks"] is JsonArray allowedMarks)
            {
                for (var i = 0; i < allowedMarks.Count; i++)
                {
                    if ((string?)allowedMarks[i]?["type"] is { } mark && !marks.Contains(mark))
                    {
                        return ($"{path}/marks/{i}", $"can't contain '{mark}' marks; the field allows {(marks.Count == 0 ? "no marks" : string.Join(", ", marks))}");
                    }
                }
            }
            if (obj["content"] is JsonArray content)
            {
                for (var i = 0; i < content.Count; i++)
                {
                    if (Walk(content[i], $"{path}/content/{i}") is { } found)
                    {
                        return found;
                    }
                }
            }
            return null;
        }
    }
}
