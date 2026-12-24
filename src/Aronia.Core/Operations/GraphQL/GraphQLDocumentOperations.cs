using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Aronia.Events;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.GraphQL;

/// <summary>
/// What checking a GraphQL document against the read schema found (<see cref="IGraphQLDocumentChecker"/>): the operations
/// it defines (by name; an anonymous one is <c>""</c>), and why it isn't valid (empty when it is).
/// </summary>
public sealed record GraphQLDocumentCheck(IReadOnlyList<string> Operations, IReadOnlyList<string> Errors, string SchemaHash);

/// <summary>
/// Checks GraphQL documents against the read schema: parsing, the shape limits and validation, exactly as a request's
/// document is checked before it runs (docs/spec/06-api.md#graphql). <c>Aronia.GraphQL</c>'s executor is the one the host
/// registers; the domain core stays free of a GraphQL parser.
/// </summary>
public interface IGraphQLDocumentChecker
{
    /// <summary>The longest document (characters) a request may send, which a trusted document may not pass either.</summary>
    int MaxDocumentLength { get; }

    GraphQLDocumentCheck Check(string document);
}

/// <summary>Trusted documents' ids: the lowercase hex SHA-256 of the document's UTF-8 text, sent bare or as <c>sha256:&lt;hex&gt;</c>.</summary>
public static class GraphQLDocumentIds
{
    public const string Prefix = "sha256:";

    /// <summary>The id of a document's text: exactly these characters, nothing normalized.</summary>
    public static string Of(string document) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(document)));

    /// <summary>An id as a request sends it (<c>&lt;hex&gt;</c> or <c>sha256:&lt;hex&gt;</c>, either case), as stored; or false.</summary>
    public static bool TryParse(string? text, out string id)
    {
        id = "";
        if (text is null)
        {
            return false;
        }
        var hex = text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? text[Prefix.Length..] : text;
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit))
        {
            return false;
        }
        id = hex.ToLowerInvariant();
        return true;
    }
}

[Operation("graphql.registerDocuments", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.GraphQLRegister], Idempotent = true, MaxInputBytes = InputSizes.Content,
    Summary = "Register trusted GraphQL documents, which the Query API runs in production by id (GET /api/query/v1/graphql?id=<sha256>): a front end's deploy pipeline sends the documents aronia codegen extracted (aronia graphql register). Each is checked against the current schema (parsed, within the limits, valid) and stored by the SHA-256 of its text, so registering one again changes nothing. One that doesn't check refuses the whole call.")]
[HttpEndpoint("POST", "graphql/documents")]
[OperationExample("Register a page's query", """{ "documents": ["query ArticlePage($path: String!) { resolve(path: $path) { __typename } }"] }""")]
[OperationReasons(UsageReason.BadDocument, UsageReason.NotSupported)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RegisterGraphQLDocuments : IOperation<GraphQLDocumentsRegistered>, IValidatableOperation
{
    /// <summary>The documents' texts, exactly as the front end will send their ids (1 to 500).</summary>
    public required IReadOnlyList<string> Documents { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Documents is null || Documents.Count is 0 or > MaxDocuments)
        {
            yield return new ProblemError("/documents", "badInput", $"documents holds 1 to {MaxDocuments} documents");
            yield break;
        }
        for (var i = 0; i < Documents.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(Documents[i]))
            {
                yield return new ProblemError($"/documents/{i}", "badInput", "a document can't be empty");
            }
        }
    }

    /// <summary>The most documents one call registers.</summary>
    public const int MaxDocuments = 500;
}

/// <summary>One registered document: its id, its operations, and whether this call stored it (false: it was there already).</summary>
public sealed record GraphQLDocumentRegistration(string Id, IReadOnlyList<string> Operations, bool Created);

/// <summary>What <c>graphql.registerDocuments</c> did: each document in the order sent (duplicates once), and how many it stored.</summary>
public sealed record GraphQLDocumentsRegistered(IReadOnlyList<GraphQLDocumentRegistration> Items, int Created, int Unchanged, string SchemaHash);

[Operation("graphql.listDocuments", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Access.Permissions.GraphQLRegister],
    Summary = "List the trusted GraphQL documents, newest first, each checked against the current schema: valid is false (with the problem) for one a schema change broke, which the Query API refuses until a front end registers a fixed one.")]
[HttpEndpoint("GET", "graphql/documents")]
[OperationExample("Every trusted document", "{}")]
[OperationExample("With their text", """{ "text": true, "limit": 20 }""")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListGraphQLDocuments : IOperation<GraphQLDocumentList>
{
    /// <summary>Include each document's text.</summary>
    public bool? Text { get; init; }

    /// <summary>At most this many (default 50, at most 200).</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 200)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public string? After { get; init; }
}

/// <summary>A trusted document as listed: whether it is valid against the current schema, and why not.</summary>
public sealed record GraphQLDocumentView(string Id, IReadOnlyList<string> Operations, DateTimeOffset RegisteredAt, ActorRef RegisteredBy, bool Valid, string? Problem,
    string? Document);

public sealed record GraphQLDocumentList(IReadOnlyList<GraphQLDocumentView> Items, string? Next, string SchemaHash);

/// <summary>The audit record of a registration: the ids it stored and their operations.</summary>
public sealed record GraphQLDocumentsPayload(IReadOnlyList<string> Ids, IReadOnlyList<string> Operations);

internal sealed class RegisterGraphQLDocumentsHandler(IGraphQLDocumentChecker? checker = null) : IOperationHandler<RegisterGraphQLDocuments, GraphQLDocumentsRegistered>
{
    public async ValueTask<GraphQLDocumentsRegistered> Handle(RegisterGraphQLDocuments op, OperationContext ctx, CancellationToken ct)
    {
        var docs = GraphQLDocumentRules.Checker(checker);
        var texts = new List<(string Id, string Text, GraphQLDocumentCheck Check)>();
        var errors = new List<ProblemError>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < op.Documents.Count; i++)
        {
            var text = op.Documents[i];
            var id = GraphQLDocumentIds.Of(text);
            if (!seen.Add(id))
            {
                continue;
            }
            if (text.Length > docs.MaxDocumentLength)
            {
                errors.Add(new ProblemError($"/documents/{i}", "badDocument", $"the document is {text.Length} characters long; at most {docs.MaxDocumentLength}"));
                continue;
            }
            var check = docs.Check(text);
            if (check.Errors.Count > 0)
            {
                errors.Add(new ProblemError($"/documents/{i}", "badDocument", string.Join(" ", check.Errors)));
                continue;
            }
            if (check.Operations.Count == 0)
            {
                errors.Add(new ProblemError($"/documents/{i}", "badDocument", "the document defines no operation"));
                continue;
            }
            texts.Add((id, text, check));
        }
        if (errors.Count > 0)
        {
            throw Fail.Usage(UsageReason.BadDocument, $"{errors.Count} of the documents don't check against the current schema; nothing was registered.",
                "Fix them against the committed aronia.graphql (errors[] has each one's problem), run aronia codegen again and register.", errors);
        }
        var schemaHash = texts.Count > 0 ? texts[0].Check.SchemaHash : "";
        var existing = (await ctx.Session.Schema.GetGraphQLDocumentsAsync([.. texts.Select(t => t.Id)], ct).ConfigureAwait(false)).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in texts.Select(t => t.Id).Order(StringComparer.Ordinal))
        {
            ctx.Observe("graphql-document:" + id, existing.Contains(id) ? "registered" : "new");
        }
        var created = texts.Where(t => !existing.Contains(t.Id)).ToList();
        if (!ctx.DryRun && created.Count > 0)
        {
            // What this call stored is what the store says it added: a concurrent registration of the same documents
            // that committed first added them (its insert wins, ours does nothing), so it alone reports them created and
            // emits the event.
            var added = (await ctx.Session.Schema.AddGraphQLDocumentsAsync([.. created.Select(t => new GraphQLDocumentRow(t.Id, t.Text, t.Check.Operations, ctx.Now,
                ctx.Actor.ToRef(), t.Check.SchemaHash))], ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
            created = [.. created.Where(t => added.Contains(t.Id))];
            if (created.Count > 0)
            {
                ctx.Emit(EventTypes.GraphQLDocumentsRegistered, null,
                    new GraphQLDocumentsPayload([.. created.Select(t => t.Id)], [.. created.SelectMany(t => t.Check.Operations).Distinct(StringComparer.Ordinal)]),
                    AroniaJson.Context.GraphQLDocumentsPayload);
            }
        }
        var createdIds = created.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        return new GraphQLDocumentsRegistered([.. texts.Select(t => new GraphQLDocumentRegistration(t.Id, t.Check.Operations, createdIds.Contains(t.Id)))],
            created.Count, texts.Count - created.Count, schemaHash);
    }
}

internal sealed class ListGraphQLDocumentsHandler(IGraphQLDocumentChecker? checker = null) : IOperationHandler<ListGraphQLDocuments, GraphQLDocumentList>
{
    public async ValueTask<GraphQLDocumentList> Handle(ListGraphQLDocuments op, OperationContext ctx, CancellationToken ct)
    {
        var docs = GraphQLDocumentRules.Checker(checker);
        var limit = Math.Clamp(op.Limit ?? 50, 1, 200);
        (DateTimeOffset, string)? after = null;
        if (op.After is { Length: > 0 } cursor)
        {
            var at = cursor.LastIndexOf('|');
            after = at > 0 && DateTimeOffset.TryParse(cursor[..at], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var time)
                ? (time, cursor[(at + 1)..])
                : throw Fail.Usage(UsageReason.BadInput, "after isn't a next value this list gave.", "Send the next of the previous page unchanged.", [new ProblemError("/after", "badInput", "unknown cursor")]);
        }
        var rows = await ctx.Session.Schema.ListGraphQLDocumentsAsync(limit + 1, after, ct).ConfigureAwait(false);
        var items = new List<GraphQLDocumentView>();
        var schemaHash = "";
        foreach (var row in rows.Take(limit))
        {
            // Checked against the schema served now, so a list after a schema change flags what it broke.
            var check = docs.Check(row.Document);
            schemaHash = check.SchemaHash;
            var problem = check.Errors.Count > 0 ? string.Join(" ", check.Errors) : null;
            items.Add(new GraphQLDocumentView(row.Id, row.Operations, row.RegisteredAt, row.RegisteredBy, problem is null, problem, op.Text == true ? row.Document : null));
        }
        var last = rows.Count > limit ? rows[limit - 1] : null;
        return new GraphQLDocumentList(items, last is null ? null : $"{last.RegisteredAt:O}|{last.Id}", schemaHash);
    }
}

internal static class GraphQLDocumentRules
{
    public static IGraphQLDocumentChecker Checker(IGraphQLDocumentChecker? checker) => checker
        ?? throw Fail.Usage(UsageReason.NotSupported, "This host doesn't serve GraphQL, so it has no trusted documents.", "Register documents with a host that serves the Query API (AddAronia()).");
}
