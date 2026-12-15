using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Assistant;

/// <summary>
/// The pointed element (M22-C, docs/spec/08-agents.md#context-from-the-admin): the admin sends only where the person
/// pointed (<c>entry</c>, <c>locale</c>, <c>path</c> and the <c>changeset</c> the page showed, null for the shared drafts);
/// the host checks the reference, reads the value as the person's assistant (<c>entries.get</c> through the executor at
/// that layer, so their rights and the assistant's withholding of personal data apply), and puts the field's label, the
/// entry's title and the value in the turn's context. Nothing the browser says about the value is believed.
/// </summary>
internal static class PointedElement
{
    /// <summary>The longest path a pointer may name.</summary>
    public const int MaxPathLength = 300;

    /// <summary>A value longer than this as JSON goes as <c>valueTooLong</c> with its length, never cut.</summary>
    public const int MaxValueLength = 8_000;

    /// <summary>JSON for the model: text as it is (non-ASCII unescaped), since it is read, not embedded in HTML.</summary>
    public static readonly JsonSerializerOptions ModelJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = AssistantJsonContext.Default };

    /// <summary>A pointer, checked: the entry, the locale, the path and the layer.</summary>
    public sealed record Reference(Guid Entry, string? Locale, string Path, Guid? Changeset);

    /// <summary>Checks <c>context.pointed</c>'s shape (refused with <c>badInput</c> otherwise); null when there is none.</summary>
    public static Reference? Parse(JsonObject? context)
    {
        if (context?["pointed"] is not { } node)
        {
            return null;
        }
        static ProblemException Bad(string at, string why) =>
            Fail.Usage(UsageReason.BadInput, "'context.pointed' is { entry, locale, path, changeset }: where the person pointed.", null,
                [new ProblemError("/context/pointed" + at, "badInput", why)]);
        if (node is not JsonObject pointed)
        {
            throw Bad("", "not an object");
        }
        if (Conversation.Text(pointed["entry"]) is not { } entryText || !Guid.TryParse(entryText, out var entry))
        {
            throw Bad("/entry", "not a uuid");
        }
        string? locale = null;
        if (pointed["locale"] is { } l && l.GetValueKind() != JsonValueKind.Null)
        {
            locale = Conversation.Text(l) is { Length: > 0 and <= 35 } text ? text : throw Bad("/locale", "not a locale");
        }
        if (Conversation.Text(pointed["path"]) is not { Length: > 0 and <= MaxPathLength } path || !Parses(path))
        {
            throw Bad("/path", $"not a field path of at most {MaxPathLength} characters");
        }
        Guid? changeset = null;
        if (pointed["changeset"] is { } c && c.GetValueKind() != JsonValueKind.Null)
        {
            changeset = Guid.TryParse(Conversation.Text(c), out var id) ? id : throw Bad("/changeset", "not a uuid");
        }
        return new Reference(entry, locale, path, changeset);
    }

    /// <summary>A path's shape (<c>heading</c>, <c>seo.title</c>, <c>sections[k:7Hq2].headline</c>); the schema decides the rest.</summary>
    private static bool Parses(string path)
    {
        var i = 0;
        var first = true;
        while (i < path.Length)
        {
            if (path[i] == '[')
            {
                if (first || !path.AsSpan(i).StartsWith("[k:", StringComparison.Ordinal))
                {
                    return false;
                }
                var end = path.IndexOf(']', i);
                if (end < 0 || end == i + 3 || path.AsSpan(i + 3, end - i - 3).ContainsAnyExcept(KeyChars))
                {
                    return false;
                }
                i = end + 1;
                continue;
            }
            if (!first)
            {
                if (path[i] != '.')
                {
                    return false;
                }
                i++;
            }
            var start = i;
            while (i < path.Length && (char.IsAsciiLetterOrDigit(path[i]) || path[i] == '_'))
            {
                i++;
            }
            if (i == start || !char.IsAsciiLetter(path[start]))
            {
                return false;
            }
            first = false;
        }
        return !first;
    }

    private static readonly System.Buffers.SearchValues<char> KeyChars =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-");

    /// <summary>
    /// What the turn's context carries for <paramref name="pointer"/>: the reference with the field's label, the entry's
    /// title and the value, or <c>unavailable</c> with why (<c>notFound</c>, <c>noField</c>, or the read's refusal).
    /// </summary>
    public static async Task<JsonObject> ResolveAsync(Reference pointer, Actor actor, OperationExecutor executor, SchemaRegistry schema, CancellationToken ct)
    {
        var resolved = new JsonObject
        {
            ["entry"] = pointer.Entry.ToString(),
            ["locale"] = pointer.Locale,
            ["path"] = pointer.Path,
            ["layer"] = pointer.Changeset?.ToString() ?? "shared",
        };
        EntryView view;
        try
        {
            view = await executor.ExecuteAsync(new GetEntry { Entry = new EntryRef(pointer.Entry), Locale = pointer.Locale, Changeset = pointer.Changeset },
                new ExecutionOptions(actor), ct).ConfigureAwait(false);
        }
        catch (ProblemException ex)
        {
            resolved["unavailable"] = ex.Problem.Reason ?? ex.Problem.Code.WireName();
            return resolved;
        }
        if (schema.Schema.FindType(view.Type) is not { } type)
        {
            resolved["unavailable"] = "noField";
            return resolved;
        }
        FieldSchema field;
        FieldSchema top;
        JsonNode? value;
        var withheld = view.Withheld ?? [];
        try
        {
            // A withheld field is gone from the view: its path is read against an empty value, for its label only.
            (field, top, value) = Drafts.ReadPath(type, view.Fields, pointer.Path);
        }
        catch (ProblemException) when (type.FindField(TopKey(pointer.Path)) is { } named && withheld.Contains(named.Key))
        {
            (field, top, value) = (named, named, null);
        }
        catch (ProblemException)
        {
            resolved["unavailable"] = "noField";
            return resolved;
        }
        resolved["field"] = Labels(schema).GetValueOrDefault((field.Owner, field.Key)) ?? field.Key;
        // The title, unless it comes from a field the assistant doesn't get.
        if (view.Sys.Title is { Length: > 0 } title && !type.TitleFields.Any(withheld.Contains))
        {
            resolved["title"] = title;
        }
        if (withheld.Contains(top.Key))
        {
            resolved["withheld"] = true;
            return resolved;
        }
        if (value is null)
        {
            resolved["value"] = null;
            return resolved;
        }
        var length = value.ToJsonString(ModelJson).Length;
        if (length > MaxValueLength)
        {
            resolved["valueTooLong"] = true;
            resolved["valueLength"] = length;
        }
        else
        {
            resolved["value"] = value.DeepClone();
        }
        return resolved;
    }

    private sealed record LabelCache(string Manifest, Dictionary<(string, string), string> Labels);

    private static LabelCache? _labels;

    /// <summary>The fields' labels from the manifest (types' and objects' fields, by owner and key), read once per manifest.</summary>
    private static Dictionary<(string, string), string> Labels(SchemaRegistry schema)
    {
        var json = schema.Model.ManifestJson;
        if (_labels is { } kept && ReferenceEquals(kept.Manifest, json))
        {
            return kept.Labels;
        }
        var labels = new Dictionary<(string, string), string>();
        var manifest = JsonNode.Parse(json)!.AsObject();
        void Add(string? owner, JsonNode? fields)
        {
            foreach (var f in fields as JsonArray ?? [])
            {
                if (owner is not null && (string?)f?["key"] is { } key && (string?)f["label"] is { Length: > 0 } label)
                {
                    labels[(owner, key)] = label;
                }
            }
        }
        foreach (var t in manifest["types"] as JsonArray ?? [])
        {
            Add((string?)t?["key"], t?["fields"]);
        }
        foreach (var o in manifest["objects"] as JsonArray ?? [])
        {
            Add((string?)o?["name"], o?["fields"]);
        }
        _labels = new LabelCache(json, labels);
        return labels;
    }

    private static string TopKey(string path)
    {
        var end = path.IndexOfAny(['.', '[']);
        return end < 0 ? path : path[..end];
    }
}
