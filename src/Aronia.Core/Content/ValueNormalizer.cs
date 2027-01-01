using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>What a reference points from: a reference field, an asset field, a link, a rich-text link or a shared component.</summary>
public enum ReferenceKind
{
    Ref,
    Asset,
    Link,
    RichTextLink,
    Component,
}

/// <summary>
/// A reference met while normalising a value, still to be checked against storage: the target must exist and have an
/// allowed type. <see cref="Node"/> is the stored reference object (<c>{ "id" }</c>), whose <c>type</c> the resolver fills in.
/// </summary>
/// <param name="Required">Whether published content needs the target live: a required field's reference, or a shared component.</param>
/// <summary>An asset's blob value met while normalising: checked against <c>blobs</c> (and filled in from it) before it is stored.</summary>
public sealed record PendingBlob(JsonObject Node, string Pointer, FieldSchema Field);

public sealed record PendingReference(JsonObject Node, string Pointer, string FieldKey, ReferenceKind Kind, IReadOnlyList<string>? AllowedTypes, bool Required = false)
{
    /// <summary>Where the reference is in the input's source when it came from Markdown (<c>Markdown line 3, column 7</c>), for error messages.</summary>
    public string? Source { get; init; }
}

/// <summary>
/// Checks and normalises values written through any surface into their stored form, for every field kind: scalars
/// and rich text as <see cref="FieldValues"/> does, plus references (<c>{ "id", "type" }</c>), links, plain objects
/// and components (<c>{ "key", "type", "fields" }</c> or <c>{ "key", "type", "ref" }</c> for a shared one). Anything
/// the API returns is accepted back unchanged: reference stubs lose their <c>sys</c>, resolved links their <c>url</c>,
/// and shared components their resolved <c>fields</c>. References are collected for <see cref="ReferenceResolver"/>.
/// </summary>
public sealed partial class ValueNormalizer(ContentSchema schema)
{
    /// <summary>How deep components may nest inside components.</summary>
    public const int MaxComponentDepth = 4;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,15}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    public ContentSchema Schema { get; } = schema;

    /// <summary>The most rich-text nodes a part may have (<see cref="RichTextOptions.MaxNodes"/>), Markdown input's converted documents included.</summary>
    public int MaxRichTextNodes { get; init; } = RichTextValidator.DefaultMaxNodes;

    /// <summary>A plan's keys while it applies: Markdown's key links (<c>aronia:$routes</c>) resolve with them; without them they keep their text (<c>keyLink</c>).</summary>
    public Func<string, Guid?>? MarkdownKeys { get; init; }

    /// <summary>Markdown already parsed for a plan's key links, by its text, taken once per value.</summary>
    public Dictionary<string, MarkdownResult>? ParsedMarkdown { get; init; }

    /// <summary>
    /// The node budget of the part the values normalised from here on go into (<see cref="Drafts.Prepare"/> sets it per
    /// change); when null, each rich-text value has <see cref="MaxRichTextNodes"/> of its own.
    /// </summary>
    public RichTextBudget? RichTextBudget { get; set; }

    /// <summary>Each part's budget, as <see cref="Drafts.Prepare"/> found it: checked again on the part as written (<see cref="CheckRichTextNodes"/>).</summary>
    public Dictionary<IFieldSet, RichTextBudget> PartBudgets { get; } = [];

    /// <summary>Refuses a part as written that has more rich-text nodes than its budget allows (after overlapping patch paths, say).</summary>
    public void CheckRichTextNodes(JsonObject snapshot)
    {
        foreach (var (part, budget) in PartBudgets)
        {
            budget.Check(Schema, part, snapshot);
        }
    }

    /// <summary>
    /// On a host whose model is older than the applied one: the nested fields only that one has, accepted as the entry holds
    /// them (<see cref="UnknownFields"/>). Null elsewhere.
    /// </summary>
    internal UnknownFields? Unknown { get; init; }

    /// <summary>Looked at for every value, so that a large one stops when the caller has gone.</summary>
    internal CancellationToken Cancellation { get; init; }

    /// <summary>The references met so far, to resolve before the values are stored.</summary>
    public List<PendingReference> References { get; } = [];

    /// <summary>
    /// Which nested fields to note in <see cref="LeftOut"/>: those the writer may not change, or that hold one. Null notes none.
    /// </summary>
    internal Func<FieldSchema, bool>? KeepsLeftOut { get; init; }

    /// <summary>
    /// The nested fields of <see cref="KeepsLeftOut"/> that the values left out, by the normalised object they are in
    /// (the object itself, not one equal to it), which has their defaults: a writer who may not change one keeps its value.
    /// </summary>
    internal Dictionary<JsonObject, HashSet<string>> LeftOut { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The blob values met so far, to check and fill in from <c>blobs</c> before the values are stored.</summary>
    public List<PendingBlob> Blobs { get; } = [];

    /// <summary>What normalising reported without refusing: Markdown a rich-text field couldn't express (<c>markdownUnsupported</c>).</summary>
    public List<WriteWarning> Notes { get; } = [];

    /// <summary>Normalises one field's value at a JSON Pointer.</summary>
    public JsonNode? Normalize(FieldSchema field, JsonNode? value, string pointer) => Normalize(field, value, pointer, 0);

    /// <summary>
    /// Normalises one item of a list of components or plain objects (a patch that replaces an item by its key).
    /// </summary>
    public JsonObject NormalizeItem(FieldSchema list, JsonNode? value, string pointer) => list.Kind == FieldKind.Objects
        ? value is null ? throw FieldValues.Invalid(list, pointer, "can't hold null; remove the item instead") : ObjectItem(list, value, pointer, 0)
        : Component(list, value, pointer, 0) ?? throw FieldValues.Invalid(list, pointer, "can't hold null; remove the component instead");

    private JsonNode? Normalize(FieldSchema field, JsonNode? value, string pointer, int depth)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (value is null)
        {
            if (field.IsList)
            {
                return new JsonArray();
            }
            if (!field.AcceptsNull)
            {
                throw FieldValues.Invalid(field, pointer, "can't be null; send it in 'unset' to restore its default");
            }
            return null;
        }

        switch (field.Kind)
        {
            case FieldKind.RichText:
                // Markdown and HTML for agents and imports (06): { "$markdown": "## Intro…" } / { "$html": "<h2>…" }
                // become the AST, then are validated like any other document; what they couldn't express is reported,
                // not refused.
                MarkdownResult? converted = null;
                HtmlResult? html = null;
                var budget = RichTextBudget ?? new RichTextBudget(MaxRichTextNodes);
                if (value is JsonObject { Count: 1 } wrapper && wrapper["$markdown"] is JsonValue markdown)
                {
                    if (markdown.GetValueKind() != System.Text.Json.JsonValueKind.String)
                    {
                        throw FieldValues.Invalid(field, pointer + "/$markdown", "must be Markdown as a string");
                    }
                    var source = markdown.GetValue<string>();
                    if (source.Length > Markdown.MaxLength)
                    {
                        throw FieldValues.Invalid(field, pointer + "/$markdown", $"is {source.Length:N0} characters of Markdown; at most {Markdown.MaxLength:N0} are taken in one value",
                            "Send less Markdown per value, or the rich-text document itself.");
                    }
                    try
                    {
                        if (ParsedMarkdown is not null && ParsedMarkdown.Remove(source, out var parsed))
                        {
                            // The plan already parsed this text for its key links; the document is this write's own.
                            converted = parsed;
                        }
                        else
                        {
                            // What is left of the part's budget: the conversion stops as soon as its document passes it.
                            converted = Within(budget, room => Markdown.ToRichText(source, room, MarkdownKeys), ex => ex is MarkdownTooLargeException { TooManyNodes: true });
                        }
                    }
                    catch (MarkdownTooLargeException ex) when (ex.TooManyNodes)
                    {
                        throw budget.Exceeded(field.Key, pointer + "/$markdown");
                    }
                    catch (MarkdownTooLargeException ex)
                    {
                        throw FieldValues.Invalid(field, pointer + "/$markdown", ex.Message.TrimEnd('.'),
                            "Send less Markdown per value, or the rich-text document itself.");
                    }
                    foreach (var kind in converted.Issues.GroupBy(i => i.Kind))
                    {
                        var places = string.Join(", ", kind.Take(5).Select(i => $"line {i.Line}, column {i.Column}")) + (kind.Count() > 5 ? ", …" : "");
                        Notes.Add(new WriteWarning("markdownUnsupported", $"{pointer}/content/{kind.First().Block}",
                            $"The Markdown had what rich text can't express ({kind.Key}, at {places}); it was kept as text or left out."));
                    }
                    value = converted.Document;
                }
                else if (value is JsonObject { Count: 1 } htmlWrapper && htmlWrapper.ContainsKey("$html"))
                {
                    if (htmlWrapper["$html"] is not JsonValue htmlValue || htmlValue.GetValueKind() != System.Text.Json.JsonValueKind.String)
                    {
                        throw FieldValues.Invalid(field, pointer + "/$html", "must be HTML as a string");
                    }
                    var source = htmlValue.GetValue<string>();
                    if (source.Length > Html.MaxLength)
                    {
                        throw FieldValues.Invalid(field, pointer + "/$html", $"is {source.Length:N0} characters of HTML; at most {Html.MaxLength:N0} are taken in one value",
                            "Send less HTML per value, or the rich-text document itself.");
                    }
                    var allow = field.Manifest.Allow is { } declared ? new HtmlAllow(declared.Nodes, declared.Marks) : null;
                    try
                    {
                        html = Within(budget, room => Html.ToRichText(source, room, allow), ex => ex is HtmlTooLargeException { TooManyNodes: true });
                    }
                    catch (HtmlTooLargeException ex) when (ex.TooManyNodes)
                    {
                        throw budget.Exceeded(field.Key, pointer + "/$html");
                    }
                    catch (HtmlTooLargeException ex)
                    {
                        throw FieldValues.Invalid(field, pointer + "/$html", ex.Message.TrimEnd('.'),
                            "Send less HTML per value, or the rich-text document itself.");
                    }
                    foreach (var issue in html.Issues.GroupBy(i => (i.Kind, i.Name)))
                    {
                        var places = string.Join(", ", issue.Take(5).Select(i => $"line {i.Line}, column {i.Column}")) + (issue.Count() > 5 ? ", …" : "");
                        var what = string.IsNullOrEmpty(issue.Key.Name) ? issue.Key.Kind : $"{issue.Key.Kind} {issue.Key.Name}";
                        Notes.Add(new WriteWarning("htmlUnsupported", $"{pointer}/content/{issue.First().Block}",
                            $"The HTML had what rich text can't express ({what}, at {places}); it was kept as text or left out."));
                    }
                    if (html.OmittedIssues > 0)
                    {
                        Notes.Add(new WriteWarning("htmlUnsupported", pointer,
                            $"{html.OmittedIssues:N0} more HTML construct(s) were not reported; only the {Html.MaxIssues} most important are named."));
                    }
                    value = html.Document;
                }
                // Each internal link's first place in the Markdown, by id, for the problems that name it.
                Dictionary<string, MarkdownLink>? links = null;
                if (converted is { Links.Count: > 0 })
                {
                    links = new Dictionary<string, MarkdownLink>(StringComparer.Ordinal);
                    foreach (var link in converted.Links)
                    {
                        links.TryAdd(link.Id, link);
                    }
                }
                // A converted document is this write's own, so it is validated in place rather than copied.
                return RichTextValidator.CheckAllowed(field, RichTextValidator.Validate(field.Key, value, pointer,
                    (node, at) => References.Add(new PendingReference(node, at, field.Key, ReferenceKind.RichTextLink, null)
                    {
                        Source = (string?)node["id"] is { } id && links?.GetValueOrDefault(id) is { } link
                            ? $"Markdown line {link.Line}, column {link.Column}{(link.Key is null ? "" : $", {Markdown.KeyLinkPrefix}{link.Key}")}" : null,
                    }),
                    field.Components.Count == 0 ? null : (node, at) => RichTextComponent(field, node, at, depth), budget, copy: converted is null && html is null,
                    budgetPointer: converted is not null ? pointer + "/$markdown" : null), pointer);
            case FieldKind.Blob:
                return Blob(field, value, pointer);
            case FieldKind.Ref:
                return Reference(field, value, pointer, ReferenceKind.Ref);
            case FieldKind.Asset:
                return Reference(field, value, pointer, ReferenceKind.Asset);
            case FieldKind.Refs:
            {
                if (value is not JsonArray items)
                {
                    throw FieldValues.Invalid(field, pointer, "must be a list of references");
                }
                var result = new JsonArray();
                for (var i = 0; i < items.Count; i++)
                {
                    result.Add((JsonNode)(items[i] is null
                        ? throw FieldValues.Invalid(field, $"{pointer}/{i}", "can't hold null in its list")
                        : Reference(field, items[i]!, $"{pointer}/{i}", ReferenceKind.Ref)));
                }
                return result;
            }
            case FieldKind.Link:
                return Link(field, value, pointer);
            case FieldKind.Object:
                return Object(field, value, pointer, depth);
            case FieldKind.Objects:
            {
                if (value is not JsonArray items)
                {
                    throw FieldValues.Invalid(field, pointer, $"must be a list of {field.Object!.Name} items: [{{ \"key\": …, \"fields\": {{ … }} }}]");
                }
                var result = new JsonArray();
                for (var i = 0; i < items.Count; i++)
                {
                    result.Add((JsonNode)ObjectItem(field, items[i], $"{pointer}/{i}", depth));
                }
                return result;
            }
            case FieldKind.Component:
                return Component(field, value, pointer, depth);
            case FieldKind.Components:
            {
                if (value is not JsonArray items)
                {
                    throw FieldValues.Invalid(field, pointer, "must be a list of components");
                }
                var result = new JsonArray();
                for (var i = 0; i < items.Count; i++)
                {
                    result.Add((JsonNode?)Component(field, items[i], $"{pointer}/{i}", depth));
                }
                return result;
            }
            default:
                return FieldValues.Normalize(field, value, pointer);
        }
    }

    /// <summary>Converts within the nodes that surely remain, and again within all that do when that is too few and there are more.</summary>
    private static T Within<T>(RichTextBudget budget, Func<int, T> convert, Func<Exception, bool> tooMany)
    {
        static int Room(long nodes) => (int)Math.Clamp(nodes, 0, int.MaxValue);

        var certain = budget.Certain;
        try
        {
            return convert(Room(certain));
        }
        catch (Exception ex) when (tooMany(ex) && budget.Remaining > certain)
        {
            return convert(Room(budget.Remaining));
        }
    }

    private static readonly HashSet<string> BlobServerKeys = new(StringComparer.Ordinal) { "mediaType", "size", "width", "height", "duration", "createdAt", "url", "placeholder" };

    /// <summary>
    /// An asset's blob: <c>{ "sha256": "&lt;64 hex&gt;", "name"?, "focalPoint"?: { "x", "y" } }</c>. What the server fills in
    /// (media type, size, dimensions, duration, upload time, the URL) is accepted back and replaced from <c>blobs</c>.
    /// </summary>
    private JsonObject Blob(FieldSchema field, JsonNode value, string pointer)
    {
        if (value is not JsonObject obj || obj["sha256"] is not JsonValue shaValue || shaValue.GetValueKind() != System.Text.Json.JsonValueKind.String)
        {
            throw FieldValues.Invalid(field, pointer, "must be an uploaded blob: { \"sha256\": \"…\" }", "Upload the file (POST /uploads, aronia upload) and use the sha256 it returns.");
        }
        var sha = shaValue.GetValue<string>().ToLowerInvariant();
        if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigit))
        {
            throw FieldValues.Invalid(field, pointer + "/sha256", "must be a SHA-256 in hex (64 characters)");
        }
        var result = new JsonObject { ["sha256"] = sha, ["name"] = null, ["focalPoint"] = null };
        foreach (var (key, item) in obj)
        {
            switch (key)
            {
                case "sha256":
                    break;
                case "name":
                    if (item is not null && (item is not JsonValue nameValue || nameValue.GetValueKind() != System.Text.Json.JsonValueKind.String || nameValue.GetValue<string>().Length > 200))
                    {
                        throw FieldValues.Invalid(field, pointer + "/name", "must be a file name of at most 200 characters");
                    }
                    result["name"] = item?.DeepClone();
                    break;
                case "focalPoint":
                    if (item is null)
                    {
                        break;
                    }
                    if (item is not JsonObject point || point.Count != 2 || point["x"] is not JsonValue x || point["y"] is not JsonValue y
                        || !x.TryGetValue<double>(out var px) || !y.TryGetValue<double>(out var py) || px is < 0 or > 1 || py is < 0 or > 1)
                    {
                        throw FieldValues.Invalid(field, pointer + "/focalPoint", "must be { \"x\", \"y\" } with both from 0 to 1");
                    }
                    result["focalPoint"] = new JsonObject { ["x"] = px, ["y"] = py };
                    break;
                default:
                    if (!BlobServerKeys.Contains(key))
                    {
                        throw FieldValues.Invalid(field, pointer + "/" + key, "isn't part of a blob value (sha256, name, focalPoint)");
                    }
                    break;
            }
        }
        Blobs.Add(new PendingBlob(result, pointer, field));
        return result;
    }

    /// <summary>A reference in any accepted form (a stub, a stored reference or a plain id), stored as <c>{ "id" }</c>.</summary>
    private JsonObject Reference(FieldSchema field, JsonNode value, string pointer, ReferenceKind kind)
    {
        var node = ParseReference(value) ?? throw FieldValues.Invalid(field, pointer,
            "must be a reference: the target entry's id, or an object with its \"id\"",
            field.Targets.Count == 0 ? "It allows no target types." : $"It points to one of: {string.Join(", ", field.Targets)}.");
        References.Add(new PendingReference(node, pointer, field.Key, kind, field.Targets, field.Required));
        return node;
    }

    /// <summary>Reads a reference's target into a new <c>{ "id", "type"? }</c> object, or null when it isn't one.</summary>
    internal static JsonObject? ParseReference(JsonNode? value)
    {
        string? id = value switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
            JsonObject o => ReferenceRules.Id(o),
            _ => null,
        };
        if (id is null || !Guid.TryParse(id, out var target))
        {
            return null;
        }
        var node = new JsonObject { ["id"] = target.ToString() };
        if (value is JsonObject given && ReferenceRules.Type(given) is { } type)
        {
            node["type"] = type;
        }
        return node;
    }

    private JsonObject Link(FieldSchema field, JsonNode value, string pointer)
    {
        if (value is not JsonObject link || link["kind"] is not JsonValue kindValue || kindValue.GetValueKind() != JsonValueKind.String)
        {
            throw FieldValues.Invalid(field, pointer, "must be a link: { \"kind\": \"internal\", \"ref\": … } or { \"kind\": \"external\", \"href\": … }");
        }
        var kind = kindValue.GetValue<string>();
        if (kind == "external")
        {
            CheckKeys(field, pointer, link, LinkRules.FieldExternalKeys);
            var href = link["href"] is JsonValue h && h.GetValueKind() == JsonValueKind.String ? Stega.Unmark(h.GetValue<string>()) : null;
            if (string.IsNullOrWhiteSpace(href) || !RichTextValidator.IsSafeHref(href) || href.Contains('\0', StringComparison.Ordinal))
            {
                throw FieldValues.Invalid(field, pointer + "/href", "must have an href with a safe scheme (https, http, mailto, tel) or a relative path");
            }
            return new JsonObject { ["kind"] = "external", ["href"] = href };
        }
        if (kind != "internal")
        {
            throw FieldValues.Invalid(field, pointer + "/kind", "must have a link kind of \"internal\" or \"external\"");
        }
        CheckKeys(field, pointer, link, LinkRules.FieldInternalKeys);
        var reference = ParseReference(link["ref"])
            ?? throw FieldValues.Invalid(field, pointer + "/ref", "must have an internal link \"ref\" with the target entry's \"id\"");
        References.Add(new PendingReference(reference, pointer + "/ref", field.Key, ReferenceKind.Link, null, field.Required));
        return new JsonObject
        {
            ["kind"] = "internal",
            ["ref"] = reference,
            ["anchor"] = OptionalText(field, link["anchor"], pointer + "/anchor", '#'),
            ["query"] = OptionalText(field, link["query"], pointer + "/query", '?'),
        };
    }

    private static string? OptionalText(FieldSchema field, JsonNode? value, string pointer, char prefix)
    {
        var (text, error) = ParseLinkText(value, prefix);
        if (error == LinkTextError.NotString)
        {
            throw FieldValues.Invalid(field, pointer, "must be a string or null");
        }
        if (error == LinkTextError.Invalid)
        {
            throw FieldValues.Invalid(field, pointer, "can't contain '#', whitespace, control characters, '(', ')', '<' or '>'");
        }
        return text;
    }

    /// <summary>What went wrong with a link's <c>anchor</c> or <c>query</c> text.</summary>
    internal enum LinkTextError
    {
        None,
        NotString,
        Invalid,
    }

    /// <summary>
    /// A link's <c>anchor</c> or <c>query</c> as stored: a leading <paramref name="prefix"/> stripped, empty omitted, and
    /// only characters that survive Markdown link destinations and URLs (no <c>#</c>, whitespace, control characters,
    /// parentheses or angle brackets). Shared by link fields and rich-text links.
    /// </summary>
    internal static (string? Text, LinkTextError Error) ParseLinkText(JsonNode? value, char prefix)
    {
        if (value is null)
        {
            return (null, LinkTextError.None);
        }
        if (value.GetValueKind() != JsonValueKind.String)
        {
            return (null, LinkTextError.NotString);
        }
        var text = Stega.Unmark(value.GetValue<string>()).TrimStart(prefix);
        if (!Markdown.IsSafeLinkPart(text))
        {
            return (null, LinkTextError.Invalid);
        }
        return (text.Length == 0 ? null : text, LinkTextError.None);
    }

    private JsonObject Object(FieldSchema field, JsonNode value, string pointer, int depth)
    {
        var objectSchema = field.Object!;
        if (value is not JsonObject given)
        {
            throw FieldValues.Invalid(field, pointer, $"must be an object with the fields of {objectSchema.Name}");
        }
        return Fields(objectSchema, given, pointer, depth, field.Key);
    }

    /// <summary>
    /// An item of a list of plain objects: <c>{ "key", "fields" }</c>, its fields normalised like the object's. A key is
    /// generated when it has none (like a component's), so items keep their identity across reorders.
    /// </summary>
    private JsonObject ObjectItem(FieldSchema field, JsonNode? value, string pointer, int depth)
    {
        if (value is not JsonObject item)
        {
            throw FieldValues.Invalid(field, pointer, $"must be an item {{ \"key\": …, \"fields\": {{ … }} }} of {field.Object!.Name}");
        }
        // The object's own fields given straight on the item ({ icon, page }) belong under 'fields': say so.
        var misplaced = item.Select(p => p.Key).Where(k => k is not ("key" or "fields") && field.Object!.FindField(k) is not null).ToList();
        if (misplaced.Count > 0)
        {
            var quoted = misplaced.Select(k => $"'{k}'").ToList();
            var names = quoted.Count == 1 ? quoted[0] : string.Join(", ", quoted[..^1]) + " and " + quoted[^1];
            throw FieldValues.Invalid(field, pointer + "/" + misplaced[0], $"has the property '{misplaced[0]}', which is a field of {field.Object!.Name} and goes in the item's 'fields'",
                $"An item of a list of objects is {{ key, fields: {{ … }} }}: put {names} in 'fields'.");
        }
        CheckKeys(field, pointer, item, ["key", "fields"]);
        string? key = null;
        if (item["key"] is { } keyNode)
        {
            if (keyNode.GetValueKind() != JsonValueKind.String || !KeyPattern().IsMatch(keyNode.GetValue<string>()))
            {
                throw FieldValues.Invalid(field, pointer + "/key", "has an item key that isn't 1 to 16 letters, digits, '-' and '_' (starting with a letter or digit)");
            }
            key = keyNode.GetValue<string>();
        }
        var fields = item["fields"] switch
        {
            null => [],
            JsonObject given => given,
            _ => throw FieldValues.Invalid(field, pointer + "/fields", "must be an object"),
        };
        return new JsonObject { ["key"] = key, ["fields"] = Fields(field.Object!, fields, pointer + "/fields", depth, field.Key) };
    }

    /// <summary>A full snapshot of a field set's values: given ones normalised, missing ones at their default.</summary>
    private JsonObject Fields(IFieldSet set, JsonObject given, string pointer, int depth, string owner)
    {
        foreach (var (key, _) in given)
        {
            if (set.FindField(key) is null)
            {
                throw Fail.Usage(UsageReason.UnknownField, $"'{owner}' has no field '{key}'.",
                    $"It has the fields: {string.Join(", ", set.Fields.Select(f => f.Key))}.",
                    [new ProblemError(pointer + "/" + key, "unknownField", $"'{owner}' has no field '{key}'")]);
            }
        }
        var result = new JsonObject();
        foreach (var inner in set.Fields)
        {
            if (given.TryGetPropertyValue(inner.Key, out var innerValue))
            {
                result[inner.Key] = Normalize(inner, innerValue, pointer + "/" + inner.Key, depth);
                continue;
            }
            result[inner.Key] = inner.CreateDefault();
            if (KeepsLeftOut?.Invoke(inner) == true)
            {
                (LeftOut.TryGetValue(result, out var left) ? left : LeftOut[result] = new HashSet<string>(StringComparer.Ordinal)).Add(inner.Key);
            }
        }
        return result;
    }

    private JsonObject? Component(FieldSchema field, JsonNode? value, string pointer, int depth)
    {
        if (value is null)
        {
            return field.Kind == FieldKind.Component && field.AcceptsNull
                ? null
                : throw FieldValues.Invalid(field, pointer, "can't hold null; remove the component instead");
        }
        if (depth >= MaxComponentDepth)
        {
            throw FieldValues.Invalid(field, pointer, $"nests components more than {MaxComponentDepth} levels deep");
        }
        if (value is not JsonObject item || item["type"] is not JsonValue typeValue || typeValue.GetValueKind() != JsonValueKind.String)
        {
            throw FieldValues.Invalid(field, pointer, "must be a component: { \"type\": …, \"fields\": { … } }",
                $"It allows: {string.Join(", ", field.Components)}.");
        }
        CheckKeys(field, pointer, item, ["key", "type", "sys", "fields", "ref"]);
        var typeKey = typeValue.GetValue<string>();
        if (!field.Components.Contains(typeKey) && Schema.FindTypeOrAlias(typeKey) is { IsComponent: true } renamed && field.Components.Contains(renamed.Key))
        {
            // Input (or a stored value read back) may still name a renamed component type by its earlier key.
            typeKey = renamed.Key;
        }
        if (FieldValues.DisallowedComponent(field, typeKey) is { } refused)
        {
            throw FieldValues.Invalid(field, pointer + "/type", refused, $"It allows: {string.Join(", ", field.Components)}.");
        }
        // The manifest is refused when a field allows a type that isn't a component type of the model.
        var type = Schema.FindType(typeKey)!;

        string? key = null;
        if (item["key"] is { } keyNode)
        {
            if (keyNode.GetValueKind() != JsonValueKind.String || !KeyPattern().IsMatch(keyNode.GetValue<string>()))
            {
                throw FieldValues.Invalid(field, pointer + "/key", "has a component key that isn't 1 to 16 letters, digits, '-' and '_' (starting with a letter or digit)");
            }
            key = keyNode.GetValue<string>();
        }

        var shared = item["ref"] ?? (item["sys"] as JsonObject)?["ref"];
        if (shared is not null)
        {
            if (!type.Standalone)
            {
                throw FieldValues.Invalid(field, pointer + "/sys/ref", $"refers to a shared '{typeKey}', but '{typeKey}' isn't a standalone component type");
            }
            var reference = ParseReference(shared)
                ?? throw FieldValues.Invalid(field, pointer + "/sys/ref", "must name the shared component entry's id");
            References.Add(new PendingReference(reference, pointer + "/sys/ref", field.Key, ReferenceKind.Component, [typeKey], Required: true));
            // Stored as the id alone; the reference object is checked and dropped once resolved.
            return new JsonObject { ["key"] = key, ["type"] = typeKey, ["ref"] = reference["id"]!.DeepClone() };
        }

        var fields = item["fields"] switch
        {
            null => [],
            JsonObject given => given,
            _ => throw FieldValues.Invalid(field, pointer + "/fields", "must be an object"),
        };
        return new JsonObject
        {
            ["key"] = key,
            ["type"] = typeKey,
            ["fields"] = Fields(type, fields, pointer + "/fields", depth + 1, typeKey),
        };
    }

    /// <summary>
    /// A component node in a rich-text document: <c>{ "type": "component", "attrs": { "key", "componentType", "fields" } }</c>,
    /// or <c>{ …, "attrs": { "key", "componentType", "ref" } }</c> for a shared one (a standalone component entry). Its fields
    /// are normalised like an embedded component's; a shared one is stored as the id alone.
    /// </summary>
    /// <summary>
    /// A Markdown directive's body (<c>attrs.body</c>, a rich-text document) goes into the component type's first
    /// rich-text field, which the directive mustn't also set (06).
    /// </summary>
    private JsonObject DirectiveBody(FieldSchema field, JsonObject fields, string typeKey, JsonNode body, string pointer)
    {
        if (Schema.FindTypeOrAlias(typeKey) is not { IsComponent: true } type)
        {
            return fields;
        }
        if (type.Fields.FirstOrDefault(f => f.Kind == FieldKind.RichText && !f.Retired) is not { } target)
        {
            throw FieldValues.Invalid(field, pointer, $"has a body, but '{type.Key}' has no rich-text field to hold it",
                "Set its fields as attributes (:::" + type.Key + "{name=value}) and leave the body empty.");
        }
        if (fields.ContainsKey(target.Key))
        {
            throw FieldValues.Invalid(field, pointer, $"has a body and sets '{target.Key}', which the body goes into");
        }
        fields[target.Key] = body.DeepClone();
        return fields;
    }

    private JsonObject RichTextComponent(FieldSchema field, JsonObject node, string pointer, int depth)
    {
        CheckKeys(field, pointer, node, ["type", "attrs"]);
        if (node["attrs"] is not JsonObject attrs || attrs["componentType"] is not JsonValue typeValue || typeValue.GetValueKind() != JsonValueKind.String)
        {
            throw FieldValues.Invalid(field, pointer + "/attrs", "has a component node without \"attrs\": { \"componentType\": …, \"fields\": { … } }",
                $"It allows: {string.Join(", ", field.Components)}.");
        }
        CheckKeys(field, pointer + "/attrs", attrs, ["key", "componentType", "fields", "ref", "sys", "body"]);
        var item = new JsonObject { ["type"] = typeValue.DeepClone() };
        var shared = attrs["ref"] ?? (attrs["sys"] as JsonObject)?["ref"];
        if (shared is not null)
        {
            // A shared component (a standalone component entry), by reference, like one in a component list.
            if (attrs.ContainsKey("body"))
            {
                throw FieldValues.Invalid(field, pointer + "/attrs/body", "has a body on a shared component; its fields are its entry's");
            }
            item["ref"] = shared.DeepClone();
        }
        else
        {
            item["fields"] = attrs["fields"]?.DeepClone();
            if (attrs["body"] is { } body)
            {
                item["fields"] = DirectiveBody(field, (item["fields"] as JsonObject) ?? [], typeValue.GetValue<string>(), body, pointer + "/attrs/body");
            }
        }
        if (attrs["key"] is { } key)
        {
            item["key"] = key.DeepClone();
        }
        var normalized = Component(field, item, pointer + "/attrs", depth)!;
        if (normalized["ref"] is { } reference)
        {
            return new JsonObject
            {
                ["type"] = "component",
                ["attrs"] = new JsonObject
                {
                    ["key"] = normalized["key"]?.DeepClone(),
                    ["componentType"] = normalized["type"]?.DeepClone(),
                    ["ref"] = reference.DeepClone(),
                },
            };
        }
        // The normalised fields are moved, not copied: the references collected point into them, and resolving fills in
        // their types.
        var normalizedFields = normalized["fields"];
        normalized.Remove("fields");
        return new JsonObject
        {
            ["type"] = "component",
            ["attrs"] = new JsonObject
            {
                ["key"] = normalized["key"]?.DeepClone(),
                ["componentType"] = normalized["type"]?.DeepClone(),
                ["fields"] = normalizedFields,
            },
        };
    }

    private static void CheckKeys(FieldSchema field, string pointer, JsonObject obj, string[] allowed)
    {
        foreach (var (key, _) in obj)
        {
            if (!allowed.Contains(key))
            {
                throw FieldValues.Invalid(field, pointer + "/" + key, $"has the property '{key}', which doesn't belong there");
            }
        }
    }
}
