using System.Text.Json.Nodes;
using HotChocolate.Language;
using HotChocolate.Validation;
using Microsoft.Extensions.DependencyInjection;
using Aronia.GraphQL.Sdl;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.GraphQL;

/// <summary>
/// A GraphQL request: the document, the operation to run and its variables. <see cref="DocumentId"/> names the trusted
/// document <see cref="Query"/> holds the text of (its id, the SHA-256 of the text): it is parsed and validated once per
/// schema and cached by id.
/// </summary>
public sealed record GraphQLRequest(string? Query, string? OperationName = null, JsonObject? Variables = null)
{
    public string? DocumentId { get; init; }
}

/// <summary>
/// A GraphQL response: <c>data</c>, <c>errors</c> and <c>extensions.cacheTags</c> in <see cref="Body"/>, with the cache
/// tags, whether restricted content is in it, and whether it may be cached (no root field read a preview).
/// <see cref="RequestError"/> says nothing ran (the document didn't parse, validate or stay within the limits, or its
/// variables didn't coerce): the response has no <c>data</c>, and GraphQL over HTTP answers it with 400.
/// </summary>
public sealed record GraphQLResponse(JsonObject Body, IReadOnlyList<string> CacheTags, bool Restricted, bool Cacheable)
{
    public bool RequestError { get; init; }

    /// <summary>A root field read a preview stack (a preview token): never cacheable, <c>private, no-store</c>.</summary>
    public bool Preview { get; init; }
}

/// <summary>One root field compiled: the engine call it makes, named as REST would (for tests, logs and the plan cache), and what it costs.</summary>
public sealed record CompiledField(string ResponseKey, string Root, string? Select)
{
    /// <summary>What the root field costs against <see cref="GraphQLOptions.CostBudget"/>.</summary>
    public int Cost { get; init; }
}

/// <summary>
/// Runs read-only GraphQL documents on the query engine (ADR 0017): Hot Chocolate parses and validates the document
/// against the generated schema, and nothing of its executor runs; each root field compiles to the request REST makes
/// (<c>resolve</c>, <c>entries/{id}</c>, a listing, counts, <c>tree</c>, <c>search</c>, a singleton) with a <see cref="Selection"/>
/// built from the selection set (fragments, inline fragments on unions and interfaces, aliases, variables,
/// <c>@skip</c>/<c>@include</c>), which the engine checks, plans and shapes exactly as it does REST's <c>select</c>; the
/// REST-shaped result is then projected into the GraphQL response by the same selection set.
/// </summary>
/// <remarks>
/// Limits (<see cref="GraphQLOptions"/>): the document's length before parsing; tokens, nodes and fields while parsing;
/// aliases, expanded selections and depth before validation (Hot Chocolate's validator then runs with its own caps on
/// field-merge comparisons and fragment visits, so an adversarial document can't make it quadratic); variables are
/// coerced against their declared types; then root fields, page sizes and expansion depth (the engine's checks) and the
/// cost budget are computed from what the document asks for with its variables bound.
/// </remarks>
public sealed class GraphQLExecutor : Aronia.Operations.GraphQL.IGraphQLDocumentChecker
{
    private readonly QueryEngine _engine;
    private readonly TimeProvider _clock;
    private readonly ParserOptions _parser;
    private readonly DocumentValidator _validator;
    private readonly Aronia.Storage.IStorage? _storage;

    /// <summary>The most trusted documents kept parsed (and texts kept) before the caches start over.</summary>
    private const int TrustedCacheSize = 4_096;

    /// <summary>
    /// The most characters of trusted documents' text a cache keeps before it starts over (8M characters, 16 MB): the count
    /// alone would let a few thousand documents at the length cap hold hundreds of megabytes. A parsed document weighs its
    /// text's length four times over (its syntax tree).
    /// </summary>
    private const long TrustedCacheChars = 8L * 1024 * 1024;

    /// <summary>Trusted documents' texts by id (content-addressed, so they never change).</summary>
    private readonly BoundedCache<string, string> _trustedTexts = new(TrustedCacheSize, TrustedCacheChars, StringComparer.Ordinal);

    /// <summary>Trusted documents checked once per schema: by id and the read schema's hash, the document or why it isn't valid.</summary>
    private readonly BoundedCache<(string Id, string Schema), (DocumentNode? Document, JsonArray? Errors)> _trusted = new(TrustedCacheSize, TrustedCacheChars);

    public GraphQLExecutor(QueryEngine engine, TimeProvider clock, GraphQLOptions? options = null, Aronia.Storage.IStorage? storage = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(clock);
        _engine = engine;
        _clock = clock;
        _storage = storage;
        Options = options ?? new GraphQLOptions();
        var recursion = Math.Max(64, Options.MaxDepth * 4);
        _parser = new ParserOptions(noLocations: false, allowFragmentVariables: false, maxAllowedNodes: Options.MaxNodes, maxAllowedTokens: Options.MaxTokens,
            maxAllowedFields: Options.MaxFields, maxAllowedDirectives: MaxDirectives, maxAllowedRecursionDepth: recursion);
        _parserLimits = ParserLimitMessages(Options, recursion);
        _validator = DocumentValidatorBuilder.New()
            .AddDocumentRules().AddOperationRules().AddFieldRules().AddArgumentRules().AddFragmentRules().AddValueRules().AddDirectiveRules().AddVariableRules()
            .ModifyOptions(o =>
            {
                o.MaxAllowedErrors = 20;
                o.MaxAllowedSelectionSetDepth = Options.MaxDepth + 2;
                o.MaxAllowedSelections = Options.MaxSelections;
                o.MaxAllowedFieldMergeComparisons = Options.MaxSelections * 20;
                o.MaxAllowedFragmentVisits = Options.MaxSelections;
            })
            .Build();
    }

    public GraphQLOptions Options { get; }

    /// <summary>
    /// The messages Hot Chocolate's parser aborts with when it passes one of the limits it was given (tokens, nodes,
    /// fields, directives, recursion depth): its own resource strings formatted with our limits, so a limit is told apart
    /// from a syntax error by what the parser says exactly, not by guessing at words. (It throws one exception type for both.)
    /// </summary>
    private readonly HashSet<string> _parserLimits;

    private static HashSet<string> ParserLimitMessages(GraphQLOptions options, int recursion)
    {
        var resources = new System.Resources.ResourceManager("HotChocolate.Language.Properties.LangUtf8Resources", typeof(Utf8GraphQLParser).Assembly);
        var limits = new (string Resource, int Limit)[]
        {
            ("Utf8GraphQLReader_Read_MaxAllowedTokensReached", options.MaxTokens),
            ("Utf8GraphQLParser_Start_MaxAllowedNodesReached", options.MaxNodes),
            ("Utf8GraphQLParser_Start_MaxAllowedFieldsReached", options.MaxFields),
            ("Utf8GraphQLParser_ParseDirective_MaxAllowedDirectivesReached", MaxDirectives),
            ("Utf8GraphQLParser_Start_MaxAllowedRecursionDepthReached", recursion),
        };
        var messages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (resource, limit) in limits)
        {
            var format = resources.GetString(resource, System.Globalization.CultureInfo.InvariantCulture)
                ?? throw new InvalidOperationException($"Hot Chocolate's parser has no message '{resource}' any more: update GraphQLExecutor's limit messages.");
            messages.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, format, limit));
        }
        return messages;
    }

    /// <summary>The most directives at one location.</summary>
    private const int MaxDirectives = 4;

    /// <summary>The schema of the engine's (read) content model.</summary>
    public GraphQLSchema Schema => GraphQLSchema.From(_engine.Schema);

    /// <summary>Parses a document within the length and parser limits: the document, or why it isn't one.</summary>
    internal (DocumentNode? Document, GraphQLError? Error) Parse(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return (null, new GraphQLError("The request has no document: send query (or, from M9-B2, a trusted document's id).", "badDocument"));
        }
        if (query.Length > Options.MaxDocumentLength)
        {
            return (null, new GraphQLError($"The document is {query.Length} characters long; at most {Options.MaxDocumentLength} are allowed (Aronia:GraphQL:MaxDocumentLength).", "tooComplex"));
        }
        try
        {
            return (Utf8GraphQLParser.Parse(query, _parser), null);
        }
        catch (SyntaxException ex)
        {
            var limit = _parserLimits.Contains(ex.Message);
            var error = new GraphQLError(limit ? $"The document is too large to read: {ex.Message}" : ex.Message, limit ? "tooComplex" : "badDocument");
            error.Locations.Add((ex.Line, ex.Column));
            return (null, error);
        }
        catch (Utf8EncodingException ex)
        {
            // A string literal's escape that is no character (half a surrogate pair, say); the parser doesn't say where.
            return (null, new GraphQLError(ex.Message, "badDocument"));
        }
    }

    int Aronia.Operations.GraphQL.IGraphQLDocumentChecker.MaxDocumentLength => Options.MaxDocumentLength;

    /// <summary>Checks a document as a request's is checked before it runs (parsing, the shape limits, validation) against the read schema.</summary>
    public Aronia.Operations.GraphQL.GraphQLDocumentCheck Check(string document)
    {
        var content = _engine.Schema;
        var (parsed, errors) = ParseAndValidate(document, content);
        var operations = parsed?.Definitions.OfType<OperationDefinitionNode>().Select(o => o.Name?.Value ?? "").ToList() ?? [];
        if (parsed is not null && parsed.Definitions.OfType<OperationDefinitionNode>().Any(o => o.Operation != OperationType.Query))
        {
            errors = new JsonArray(new GraphQLError("The Query API is read-only: a trusted document holds queries only.", "notSupported").ToJson());
        }
        return new Aronia.Operations.GraphQL.GraphQLDocumentCheck(operations, [.. (errors ?? []).Select(e => Located(e))], content.Hash);

        static string Located(JsonNode? error)
        {
            var message = (string?)error?["message"] ?? "";
            return error?["locations"]?[0] is { } at ? $"{message} (line {at["line"]}, column {at["column"]})" : message;
        }
    }

    /// <summary>
    /// A trusted document's text by its id (registered with <c>graphql.registerDocuments</c>), or <c>not_found</c>/<c>trustedDocument</c>.
    /// Texts are content-addressed, so a found one is kept.
    /// </summary>
    public async ValueTask<string> TrustedDocumentAsync(string id, CancellationToken ct)
    {
        if (_trustedTexts.TryGetValue(id, out var cached))
        {
            return cached;
        }
        string? text = null;
        if (_storage is not null)
        {
            await using var session = await _storage.BeginQueryReadAsync(ct).ConfigureAwait(false);
            text = (await session.Schema.GetGraphQLDocumentsAsync([id], ct).ConfigureAwait(false)).FirstOrDefault()?.Document;
        }
        if (text is null)
        {
            throw Fail.NotFound(NotFoundReason.TrustedDocument, $"No trusted document is registered with the id {id}.",
                "Register the front end's documents with the host (aronia graphql register, graphql.registerDocuments) before it sends their ids.");
        }
        _trustedTexts.Add(id, text, text.Length);
        return text;
    }

    /// <summary>A trusted document parsed, within the shape limits and validated against the read schema: once per schema, then cached by id.</summary>
    private DocumentNode Trusted(string id, string text, ContentSchema content)
    {
        var key = (id, content.Hash);
        if (!_trusted.TryGetValue(key, out var entry))
        {
            var (document, errors) = ParseAndValidate(text, content);
            entry = (document, errors);
            _trusted.Add(key, entry, 4L * text.Length);
        }
        if (entry.Document is null)
        {
            // A schema change broke it (graphql.listDocuments flags it): the front end must register a fixed one.
            var errors = new JsonArray([.. entry.Errors!.Select(e => e?.DeepClone())]);
            errors.Insert(0, new GraphQLError($"The trusted document {id} isn't valid against the schema served now; register a fixed one.", "badDocument").ToJson());
            throw new GraphQLErrors(errors);
        }
        return entry.Document;
    }

    /// <summary>Parses, checks the shape and validates a document: the document, or the errors (no data runs).</summary>
    public (DocumentNode? Document, JsonArray? Errors) ParseAndValidate(string query) => ParseAndValidate(query, _engine.Schema);

    private (DocumentNode? Document, JsonArray? Errors) ParseAndValidate(string query, ContentSchema content)
    {
        var (document, error) = Parse(query);
        if (document is null)
        {
            return (null, new JsonArray(error!.ToJson()));
        }
        try
        {
            GraphQLShape.Check(document, Options);
        }
        catch (GraphQLError ex)
        {
            return (null, new JsonArray(ex.ToJson()));
        }
        var errors = Validate(document, content);
        return errors is null ? (document, null) : (null, errors);
    }

    private JsonArray? Validate(DocumentNode document, ContentSchema content)
    {
        var result = _validator.Validate(GraphQLSchema.From(content).Definition, document);
        if (!result.HasErrors)
        {
            return null;
        }
        return [.. result.Errors.Select(e =>
        {
            var error = new GraphQLError(e.Message, "badDocument");
            foreach (var location in e.Locations ?? [])
            {
                error.Locations.Add((location.Line, location.Column));
            }
            return (JsonNode)error.ToJson();
        })];
    }

    /// <summary>
    /// Runs a request. <paramref name="scopeFor"/> gives the read scope for a root field's <c>site</c> argument (null
    /// where the host serves one site), as for a batch. The request goes by <paramref name="view"/>: the host's as it is now when null.
    /// </summary>
    public async ValueTask<GraphQLResponse> ExecuteAsync(GraphQLRequest request, Func<string?, ValueTask<ReadScope>> scopeFor, CancellationToken ct, SchemaView? view = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scopeFor);
        Prepared prepared;
        // One model for the document's checks and every root field's read, though another is applied meanwhile.
        view ??= _engine.View;
        view.EnsureReadable();
        try
        {
            prepared = Prepare(request, view.ReadSchema);
        }
        catch (GraphQLError ex)
        {
            return Failed(ex);
        }
        catch (GraphQLErrors ex)
        {
            return new GraphQLResponse(new JsonObject { ["errors"] = ex.Errors }, [], false, false) { RequestError = true };
        }
        if (prepared.Introspection is { } introspection)
        {
            // Development only (Options.Introspection): answered from the generated schema, not cacheable.
            return new GraphQLResponse(new JsonObject { ["data"] = introspection, ["extensions"] = new JsonObject { ["cacheTags"] = new JsonArray() } }, [], false, false);
        }

        var data = new JsonObject();
        var allErrors = new JsonArray();
        var tags = new List<string>();
        var sites = new HashSet<string>(StringComparer.Ordinal);
        var restricted = false;
        var cacheable = true;
        var preview = false;
        var searchFallback = false;
        var scopes = new Dictionary<string, ReadScope>(StringComparer.Ordinal);
        var cache = new QueryCache();
        var budget = new ExpansionBudget(_engine.Options.MaxExpandedSize);
        foreach (var call in prepared.Calls)
        {
            if (call.Run is null)
            {
                data[call.Key] = "Query";
                continue;
            }
            try
            {
                if (!scopes.TryGetValue(call.Site ?? "", out var scope))
                {
                    scope = (await scopeFor(call.Site).ConfigureAwait(false)) with { Cache = cache, Budget = budget, View = view };
                    scopes[call.Site ?? ""] = scope;
                }
                sites.Add(scope.Site.Id);
                preview |= scope.Preview;
                var result = await call.Run(scope, ct).ConfigureAwait(false);
                tags.AddRange(result.CacheTags);
                restricted |= result.Restricted;
                cacheable &= result.Cacheable && !scope.Preview;
                searchFallback |= result.SearchFallback;
                if (result.Problem is { } problem)
                {
                    data[call.Key] = null;
                    allErrors.Add((JsonNode)ProblemError(problem, call.Key, call.Nodes[0]));
                }
                else
                {
                    data[call.Key] = call.Project(result.Body!);
                }
            }
            catch (ProblemException ex) when (budget.Exceeded)
            {
                // The root fields are one answer: refused whole, as the operation's other limits are.
                return Failed(new GraphQLError(ex.Problem.Detail!, "tooComplex").WithHint(ex.Problem.Hint!));
            }
            catch (ProblemException ex)
            {
                data[call.Key] = null;
                allErrors.Add((JsonNode)ProblemError(ex.Problem, call.Key, call.Nodes[0]));
                // A refused or missing token depends on who asks.
                cacheable &= ex.Problem.Code is not (ProblemCode.Unauthenticated or ProblemCode.Refused);
            }
            catch (GraphQLError ex)
            {
                data[call.Key] = null;
                ex.At(call.Nodes[0].Location);
                allErrors.Add((JsonNode)ex.ToJson(call.Key));
            }
        }
        var budgeted = _engine.Options.Budget(tags, sites);
        var body = new JsonObject { ["data"] = data };
        if (allErrors.Count > 0)
        {
            body["errors"] = allErrors;
            // A root field's problem is what REST answers with a problem response, which no cache keeps (no-store): a
            // response carrying one isn't cached either, so a missing or hidden entry's error isn't served once it appears.
            cacheable = false;
        }
        var extensions = new JsonObject { ["cacheTags"] = new JsonArray([.. budgeted.Select(t => (JsonNode)t)]) };
        var leftOut = scopes.Values.Select(s => s.Cache).Distinct().Sum(c => c.OverlayLeftOut);
        if (leftOut > 0)
        {
            extensions["warnings"] = new JsonArray(new JsonObject
            {
                ["code"] = "overlayLimited",
                ["message"] = $"The preview's layers overlap in more entries than it merges (Aronia:Query:OverlayLimit); {leftOut} read as their highest layer has them.",
            });
        }
        if (searchFallback)
        {
            var warnings = extensions["warnings"] as JsonArray ?? [];
            warnings.Add((JsonNode)new JsonObject { ["code"] = SearchFallbackWarning.Code, ["message"] = SearchFallbackWarning.Message });
            extensions["warnings"] = warnings;
        }
        body["extensions"] = extensions;
        return new GraphQLResponse(body, budgeted, restricted, cacheable && !preview) { Preview = preview };
    }

    private static GraphQLResponse Failed(GraphQLError error) =>
        new(new JsonObject { ["errors"] = new JsonArray(error.ToJson()) }, [], false, false) { RequestError = true };

    /// <summary>The engine calls a document compiles to, after variables are bound (without running them).</summary>
    public IReadOnlyList<CompiledField> Compile(GraphQLRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Prepared prepared;
        try
        {
            prepared = Prepare(request, _engine.Schema);
        }
        catch (GraphQLError ex)
        {
            throw new InvalidOperationException(ex.ToJson().ToJsonString());
        }
        catch (GraphQLErrors ex)
        {
            throw new InvalidOperationException(ex.Errors.ToJsonString());
        }
        return [.. prepared.Calls.Where(c => c.Run is not null).Select(c => new CompiledField(c.Key, c.Name, c.Select) { Cost = c.Cost })];
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Preparing: parse, shape, validate, coerce variables, collect and compile root fields, the cost budget
    // ---------------------------------------------------------------------------------------------------------------

    private sealed class GraphQLErrors(JsonArray errors) : Exception("The document isn't valid.")
    {
        public JsonArray Errors { get; } = errors;
    }

    private sealed record Call(string Key, string Name, List<FieldNode> Nodes, string? Site, int Cost, string? Select,
        Func<ReadScope, CancellationToken, ValueTask<QueryResult>>? Run, Func<JsonObject, JsonNode?> Project);

    private sealed class Prepared
    {
        public List<Call> Calls { get; } = [];

        public JsonObject? Introspection { get; set; }
    }

    private Prepared Prepare(GraphQLRequest request, ContentSchema content)
    {
        DocumentNode document;
        var validated = false;
        if (request.DocumentId is { } id && request.Query is { } trusted)
        {
            document = Trusted(id, trusted, content);
            validated = true;
        }
        else
        {
            var (parsed, parseError) = Parse(request.Query);
            document = parsed ?? throw parseError!;
            GraphQLShape.Check(document, Options);
        }
        var schema = GraphQLSchema.From(content);
        var operations = document.Definitions.OfType<OperationDefinitionNode>().ToList();
        var definition = request.OperationName is { } name
            ? operations.FirstOrDefault(o => o.Name?.Value == name) ?? throw new GraphQLError($"The document has no operation '{name}'.", "badDocument")
            : operations.Count == 1 ? operations[0] : throw new GraphQLError("The document has several operations (or none): name the one to run (operationName).", "badDocument");

        var prepared = new Prepared();
        if (GraphQLIntrospection.Asks(definition, document))
        {
            if (!Options.Introspection)
            {
                throw new GraphQLError("Introspection is off here (it is answered in development only).", "introspectionOff", "refused")
                    .WithHint("Read the committed aronia.graphql beside aronia.schema.json (the model build writes it), or GET /api/query/v1/graphql/schema.");
            }
            var introspection = new Operation(schema, document, definition, GraphQLVariables.Coerce(schema, definition, request.Variables, Literal));
            prepared.Introspection = GraphQLIntrospection.Run(schema, definition, introspection.Fragments, introspection.Value, introspection.Included);
            return prepared;
        }
        if (!validated && Validate(document, content) is { } errors)
        {
            throw new GraphQLErrors(errors);
        }
        if (definition.Operation != OperationType.Query)
        {
            throw new GraphQLError("The Query API is read-only: only queries run here. Changes go through the Authoring API.", "notSupported").At(definition.Location);
        }
        var operation = new Operation(schema, document, definition, GraphQLVariables.Coerce(schema, definition, request.Variables, Literal));
        var roots = Collect(operation, [definition.SelectionSet], _ => true);
        var count = roots.Count(r => r.Nodes[0].Name.Value != "__typename");
        if (count > Options.MaxRootFields)
        {
            throw new GraphQLError($"An operation runs at most {Options.MaxRootFields} root fields; this one has {count}.", "tooComplex").At(definition.Location);
        }
        foreach (var (key, nodes) in roots)
        {
            prepared.Calls.Add(nodes[0].Name.Value == "__typename"
                ? new Call(key, "__typename", nodes, null, 0, null, null, _ => "Query")
                : CompileRoot(operation, key, nodes));
        }
        var cost = prepared.Calls.Sum(c => (long)c.Cost);
        if (cost > Options.CostBudget)
        {
            throw new GraphQLError(
                $"The operation would cost {cost}, over the budget of {Options.CostBudget} ({string.Join(", ", prepared.Calls.Where(c => c.Run is not null).Select(c => $"{c.Key}: {c.Cost}"))}).",
                "tooComplex").WithHint("Ask for smaller pages (first), expand fewer references, count by fewer fields, or split the operation (Aronia:GraphQL:CostBudget).").At(definition.Location);
        }
        return prepared;
    }

    /// <summary>A literal (a default value), as JSON.</summary>
    private static JsonNode? Literal(IValueNode node) => node switch
    {
        NullValueNode or VariableNode => null,
        StringValueNode s => s.Value,
        IntValueNode i => Integer(i),
        FloatValueNode f => Float(f),
        BooleanValueNode b => b.Value,
        EnumValueNode e => e.Value,
        ListValueNode l => new JsonArray([.. l.Items.Select(Literal)]),
        ObjectValueNode o => new JsonObject(o.Fields.Select(f => KeyValuePair.Create(f.Name.Value, Literal(f.Value)))),
        _ => null,
    };

    /// <summary>An integer literal: a whole number that fits in 64 bits (the engine's checks narrow it), or a bad document.</summary>
    internal static JsonNode Integer(IntValueNode node) =>
        long.TryParse(node.Value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new GraphQLError($"The integer {Shorten(node.Value)} is out of range.", "badDocument").At(node.Location);

    /// <summary>A float literal: a finite double, or a bad document.</summary>
    internal static JsonNode Float(FloatValueNode node) =>
        double.TryParse(node.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : throw new GraphQLError($"The number {Shorten(node.Value)} is out of range.", "badDocument").At(node.Location);

    private static string Shorten(string text) => text.Length > 40 ? text[..40] + "…" : text;

    private sealed class Operation(GraphQLSchema schema, DocumentNode document, OperationDefinitionNode definition, JsonObject variables)
    {
        public GraphQLSchema Schema { get; } = schema;

        public Dictionary<string, FragmentDefinitionNode> Fragments { get; } =
            document.Definitions.OfType<FragmentDefinitionNode>().GroupBy(f => f.Name.Value, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        public OperationDefinitionNode Definition { get; } = definition;

        public JsonObject Variables { get; } = variables;

        /// <summary>A value node with variables bound (already coerced), as JSON.</summary>
        public JsonNode? Value(IValueNode node) => node switch
        {
            VariableNode v => Variables.TryGetPropertyValue(v.Name.Value, out var value) ? value?.DeepClone() : null,
            NullValueNode => null,
            StringValueNode s => s.Value,
            IntValueNode i => Integer(i),
            FloatValueNode f => Float(f),
            BooleanValueNode b => b.Value,
            EnumValueNode e => e.Value,
            ListValueNode l => new JsonArray([.. l.Items.Select(Value)]),
            ObjectValueNode o => new JsonObject(o.Fields.Select(f => KeyValuePair.Create(f.Name.Value, Value(f.Value)))),
            _ => null,
        };

        public JsonNode? Argument(FieldNode field, string name) =>
            field.Arguments.FirstOrDefault(a => a.Name.Value == name) is { } argument ? Value(argument.Value) : null;

        public string? String(FieldNode field, string name) => Argument(field, name) switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            // An ID takes an integer literal too (validation lets only ID arguments have one where a string goes).
            JsonValue v when v.TryGetValue<long>(out var whole) => whole.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => throw new GraphQLError($"The argument '{name}' must be a string.", "badInput"),
        };

        public int? Int(FieldNode field, string name) => Argument(field, name) switch
        {
            null => null,
            JsonValue v when v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue => (int)l,
            JsonValue v when v.TryGetValue<int>(out var i) => i,
            _ => throw new GraphQLError($"The argument '{name}' must be an integer.", "badInput"),
        };

        public bool? Bool(FieldNode field, string name) => Argument(field, name) switch
        {
            null => null,
            JsonValue v when v.TryGetValue<bool>(out var b) => b,
            _ => throw new GraphQLError($"The argument '{name}' must be a boolean.", "badInput"),
        };

        public List<string>? Strings(FieldNode field, string name) => Argument(field, name) switch
        {
            null => null,
            JsonArray list => [.. list.Select(i => (string?)i).OfType<string>()],
            JsonValue v when v.TryGetValue<string>(out var one) => [one],
            _ => throw new GraphQLError($"The argument '{name}' must be a list of strings.", "badInput"),
        };

        /// <summary>Whether <c>@skip</c>/<c>@include</c> (with variables bound) keep a selection.</summary>
        public bool Included(IReadOnlyList<DirectiveNode> directives)
        {
            foreach (var directive in directives)
            {
                var condition = directive.Arguments.FirstOrDefault(a => a.Name.Value == "if") is { } a ? Value(a.Value) : null;
                var on = condition is JsonValue v && v.TryGetValue<bool>(out var b) && b;
                if ((directive.Name.Value == "skip" && on) || (directive.Name.Value == "include" && !on))
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// The fields of selection sets for an object whose type the fragments' conditions are tested against
    /// (<paramref name="applies"/>), merged by response key, in document order (the spec's CollectFields).
    /// </summary>
    private static List<(string Key, List<FieldNode> Nodes)> Collect(Operation operation, IEnumerable<SelectionSetNode> sets, Func<string, bool> applies)
    {
        var fields = new List<(string Key, List<FieldNode> Nodes)>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Walk(SelectionSetNode set)
        {
            foreach (var selection in set.Selections)
            {
                switch (selection)
                {
                    case FieldNode field when operation.Included(field.Directives):
                    {
                        var key = field.Alias?.Value ?? field.Name.Value;
                        if (index.TryGetValue(key, out var at))
                        {
                            fields[at].Nodes.Add(field);
                        }
                        else
                        {
                            index[key] = fields.Count;
                            fields.Add((key, [field]));
                        }
                        break;
                    }
                    case InlineFragmentNode inline when operation.Included(inline.Directives) && (inline.TypeCondition is null || applies(inline.TypeCondition.Name.Value)):
                        Walk(inline.SelectionSet);
                        break;
                    case FragmentSpreadNode spread when operation.Included(spread.Directives) && visited.Add(spread.Name.Value)
                        && operation.Fragments.TryGetValue(spread.Name.Value, out var fragment) && applies(fragment.TypeCondition.Name.Value):
                        Walk(fragment.SelectionSet);
                        break;
                }
            }
        }
        foreach (var set in sets)
        {
            Walk(set);
        }
        return fields;
    }

    private static IEnumerable<SelectionSetNode> Sets(IEnumerable<FieldNode> nodes) => nodes.Select(n => n.SelectionSet).OfType<SelectionSetNode>();

    /// <summary>The field nodes named <paramref name="field"/> inside a selection, for objects of type <paramref name="parentType"/>.</summary>
    private static List<FieldNode> Subfields(Operation operation, IEnumerable<FieldNode> nodes, string parentType, string field) =>
        [.. Collect(operation, Sets(nodes), t => t == parentType).Where(f => f.Nodes[0].Name.Value == field).SelectMany(f => f.Nodes)];

    private static bool Selects(Operation operation, IEnumerable<FieldNode> nodes, string parentType, string field) =>
        Collect(operation, Sets(nodes), t => t == parentType).Any(f => f.Nodes[0].Name.Value == field);

    // ---------------------------------------------------------------------------------------------------------------
    // Root fields: each compiles to an engine call (with what it costs) and a projection of its REST-shaped result
    // ---------------------------------------------------------------------------------------------------------------

    private Call CompileRoot(Operation operation, string key, List<FieldNode> nodes)
    {
        var schema = operation.Schema;
        var field = nodes[0];
        var root = field.Name.Value;
        var site = operation.String(field, "site");
        switch (root)
        {
            case "resolve":
            {
                var select = EntrySelection(operation, Subfields(operation, nodes, "EntryRoute", "entry"), schema.EntryTypes);
                var path = operation.String(field, "path") ?? "";
                var locale = operation.String(field, "locale");
                return new Call(key, root, nodes, site, Cost(schema, select, schema.EntryTypes, 1), select.ToString(),
                    (scope, ct) => _engine.ResolveAsync(scope, path, locale, select, _clock.GetUtcNow(), ct), body => ProjectResolve(operation, nodes, body));
            }
            case "entry":
            {
                var id = operation.String(field, "id");
                if (!Guid.TryParse(id, out var entryId))
                {
                    throw new GraphQLError($"'{id}' isn't an entry id.", "badInput").At(field.Location);
                }
                var select = EntrySelection(operation, nodes, schema.EntryTypes);
                var locale = operation.String(field, "locale");
                return new Call(key, root, nodes, site, Cost(schema, select, schema.EntryTypes, 1), select.ToString(),
                    (scope, ct) => _engine.EntryAsync(scope, entryId, locale, select, ct), body => ProjectEntry(operation, nodes, body));
            }
            case "entries":
            {
                var types = operation.Strings(field, "types");
                var candidates = types is null ? schema.EntryTypes : [.. types.Select(t => schema.Content.FindType(t)).OfType<ContentTypeSchema>()];
                var select = EntrySelection(operation, Subfields(operation, nodes, "EntryConnection", "nodes"), candidates, forceFragments: true);
                var request = ListingRequest(operation, field, types is null ? null : string.Join(",", types), select, Selects(operation, nodes, "EntryConnection", "totalCount"));
                return new Call(key, root, nodes, site, Cost(schema, select, candidates, PageSize(request.Limit)), select.ToString(),
                    (scope, ct) => _engine.EntriesAsync(scope, request, ct), body => ProjectConnection(operation, nodes, "EntryConnection", body));
            }
            case "search":
            {
                var types = operation.Strings(field, "types");
                var candidates = types is null ? schema.EntryTypes : [.. types.Select(t => schema.Content.FindType(t)).OfType<ContentTypeSchema>()];
                // Entries are selected under nodes and under hits' node; selecting a hit's snippet asks for snippets.
                var hits = Subfields(operation, nodes, "SearchConnection", "hits");
                var select = EntrySelection(operation, [.. Subfields(operation, nodes, "SearchConnection", "nodes"), .. Subfields(operation, hits, "SearchHit", "node")], candidates,
                    forceFragments: true);
                var request = new SearchRequest
                {
                    Snippet = Selects(operation, hits, "SearchHit", "snippet"),
                    Q = operation.String(field, "q"),
                    Mode = operation.String(field, "mode")?.ToLowerInvariant(),
                    Prefix = operation.Bool(field, "prefix"),
                    Type = types is null ? null : string.Join(",", types),
                    Locale = operation.String(field, "locale"),
                    Where = WhereOf(operation, field),
                    Limit = operation.Int(field, "first"),
                    Cursor = operation.String(field, "after"),
                    Selection = select,
                };
                return new Call(key, root, nodes, site, Cost(schema, select, candidates, PageSize(request.Limit)), select.ToString(),
                    (scope, ct) => _engine.SearchAsync(scope, request, ct), body => ProjectConnection(operation, nodes, "SearchConnection", body));
            }
            case "tree":
            {
                var rootId = operation.String(field, "root");
                Guid? rootEntry = rootId is null ? null : Guid.TryParse(rootId, out var parsed) ? parsed : throw new GraphQLError($"'{rootId}' isn't an entry id.", "badInput").At(field.Location);
                var treeTypes = schema.Content.Types.Where(t => t.IsTreePage).ToList();
                var select = EntrySelection(operation, Subfields(operation, Subfields(operation, nodes, "TreeConnection", "nodes"), "TreeItem", "entry"), treeTypes, forceFragments: true);
                var request = new TreeRequest
                {
                    Root = rootEntry,
                    Depth = operation.Int(field, "depth"),
                    Locale = operation.String(field, "locale"),
                    Limit = operation.Int(field, "first"),
                    Cursor = operation.String(field, "after"),
                    Selection = select,
                };
                return new Call(key, root, nodes, site, Cost(schema, select, treeTypes, PageSize(request.Limit)), select.ToString(),
                    async (scope, ct) =>
                    {
                        var result = await _engine.TreeAsync(scope, request, ct).ConfigureAwait(false);
                        // The connection carries the tree's version (REST's meta.treeVersion).
                        if (result.Body is { } body)
                        {
                            body["treeVersion"] = result.Meta?["treeVersion"]?.DeepClone();
                        }
                        return result;
                    }, body => ProjectTreeConnection(operation, nodes, body));
            }
        }
        if (schema.Listing(root) is { } listing)
        {
            var connection = schema.TypeName(listing.Key) + "Connection";
            var select = EntrySelection(operation, Subfields(operation, nodes, connection, "nodes"), [listing]);
            var request = ListingRequest(operation, field, listing.Key, select, Selects(operation, nodes, connection, "totalCount"));
            return new Call(key, root, nodes, site, Cost(schema, select, [listing], PageSize(request.Limit)), select.ToString(),
                (scope, ct) => _engine.EntriesAsync(scope, request, ct), body => ProjectConnection(operation, nodes, connection, body));
        }
        if (schema.Counts(root) is { } counted)
        {
            var request = new CountsRequest
            {
                Type = counted.Key,
                By = operation.String(field, "by"),
                Locale = operation.String(field, "locale"),
                Where = WhereOf(operation, field),
                Limit = operation.Int(field, "first"),
            };
            return new Call(key, root, nodes, site, CountWeight + PageSize(request.Limit), null,
                (scope, ct) => _engine.CountsAsync(scope, request, ct), body => ProjectCounts(operation, nodes, body));
        }
        if (schema.Singleton(root) is { } singleton)
        {
            var select = EntrySelection(operation, nodes, [singleton]);
            var singletonKey = operation.String(field, "key");
            var locale = operation.String(field, "locale");
            return new Call(key, root, nodes, site, Cost(schema, select, [singleton], 1), select.ToString(),
                (scope, ct) => _engine.SingletonAsync(scope, singleton.Key, singletonKey, locale, select, ct), body => ProjectEntry(operation, nodes, body));
        }
        throw new GraphQLError($"The root field '{root}' isn't served.", "notSupported").At(field.Location);
    }

    private static EntriesRequest ListingRequest(Operation operation, FieldNode field, string? type, Selection select, bool count) => new()
    {
        Type = type,
        Locale = operation.String(field, "locale"),
        Where = WhereOf(operation, field),
        Sort = SortOf(operation.Argument(field, "sort")),
        Limit = operation.Int(field, "first"),
        Cursor = operation.String(field, "after"),
        Selection = select,
        Count = count,
    };

    private static JsonObject? WhereOf(Operation operation, FieldNode field) => operation.Argument(field, "where") switch
    {
        null => null,
        JsonObject where => where,
        _ => throw new GraphQLError("The argument 'where' must be an object.", "badInput").At(field.Location),
    };

    /// <summary>
    /// What counting by a field's values costs on top of the values it may return: it reads every entry its filter matches,
    /// however few values that gives, and how many that is isn't known before it runs. It counts as two of the largest plain
    /// pages (500 entries each), so a page's listing has room for a few counts beside it, and an operation of nothing but
    /// counts is refused at ten, which <see cref="GraphQLOptions.MaxRootFields"/> would still let run.
    /// </summary>
    private const int CountWeight = 1_000;

    /// <summary>What a list of references counts as in the cost budget (its length isn't known before it is read).</summary>
    private const int RefsWeight = 10;

    private int PageSize(int? first) => first is { } n && n > 0 ? Math.Min(n, _engine.Options.MaxLimit) : _engine.Options.DefaultLimit;

    /// <summary>What a root field costs: the entries it may return times what each expands (see <see cref="GraphQLOptions.CostBudget"/>).</summary>
    private static int Cost(GraphQLSchema schema, Selection selection, IReadOnlyList<ContentTypeSchema> types, int items) =>
        (int)Math.Min(int.MaxValue, (long)items * EntryCost(schema, selection, types, 0));

    /// <summary>What one entry of one of <paramref name="types"/> costs with this selection: 1, plus each expanded reference's cost (times <see cref="RefsWeight"/> for a list).</summary>
    private static long EntryCost(GraphQLSchema schema, Selection selection, IReadOnlyList<ContentTypeSchema> types, int depth)
    {
        if (depth > 8)
        {
            return 1;
        }
        long most = 1;
        foreach (var type in types)
        {
            var own = selection.Fragments.Count == 0 ? selection : selection.ForEntryType(type.Key);
            most = Math.Max(most, 1 + Expansions(schema, own, type, depth));
        }
        return most;
    }

    private static long Expansions(GraphQLSchema schema, Selection selection, IFieldSet set, int depth)
    {
        long cost = 0;
        foreach (var (name, field) in selection.Fields)
        {
            if (set.FindField(name) is not { } schemaField || field.Expand is not { } inner)
            {
                continue;
            }
            var many = schemaField.IsList ? RefsWeight : 1;
            cost += schemaField.Kind switch
            {
                FieldKind.Ref or FieldKind.Refs or FieldKind.Asset or FieldKind.Link => many * EntryCost(schema, inner, schema.Targets(schemaField.Targets), depth + 1),
                FieldKind.Object or FieldKind.Objects when schemaField.Object is { } obj => many * Expansions(schema, inner, obj, depth + 1),
                FieldKind.Component or FieldKind.Components => many * inner.Fragments.Select(f => schema.Content.FindType(f.Key) is { } component
                    ? Expansions(schema, f.Value, component, depth + 1) : 0).DefaultIfEmpty(0).Max(),
                _ => 0,
            };
            cost = Math.Min(cost, int.MaxValue);
        }
        return cost;
    }

    /// <summary><c>[publishedOn_DESC, title_ASC]</c> as REST's <c>-publishedOn,title</c>.</summary>
    private static string? SortOf(JsonNode? sort)
    {
        var keys = sort switch
        {
            null => [],
            JsonArray list => list.Select(k => (string?)k).ToList(),
            JsonValue one => [(string?)one],
            _ => throw new GraphQLError("The argument 'sort' must be a list of sort keys.", "badInput"),
        };
        var parts = new List<string>();
        foreach (var key in keys)
        {
            var at = key?.LastIndexOf('_') ?? -1;
            if (key is null || at <= 0 || key[(at + 1)..] is not ("ASC" or "DESC"))
            {
                throw new GraphQLError($"'{key}' isn't a sort key.", "badInput");
            }
            parts.Add((key[(at + 1)..] == "DESC" ? "-" : "") + key[..at]);
        }
        return parts.Count == 0 ? null : string.Join(",", parts);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Compiling selection sets to the query plan's Selection
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The selection for an entry that may be any of <paramref name="types"/>: per type (<see cref="Selection.ForEntryType"/>),
    /// the content fields its fragments, the interfaces it implements and <c>Entry</c> select. One type: its fields
    /// directly (unless <paramref name="forceFragments"/>, for a query of several types that happens to name one).
    /// </summary>
    private static Selection EntrySelection(Operation operation, IReadOnlyList<FieldNode> nodes, IEnumerable<ContentTypeSchema> types, bool forceFragments = false)
    {
        var schema = operation.Schema;
        var candidates = types.ToList();
        var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
        foreach (var type in candidates)
        {
            var fields = Collect(operation, Sets(nodes), t => schema.Applies(type, t));
            var selection = FieldSet(operation, type, fields);
            if (selection.Fields.Count > 0)
            {
                fragments[type.Key] = selection;
            }
        }
        if (candidates.Count == 1 && !forceFragments)
        {
            return fragments.TryGetValue(candidates[0].Key, out var only) ? only : None;
        }
        return new Selection(false, true, new Dictionary<string, FieldSelection>(StringComparer.Ordinal), fragments);
    }

    private static readonly Selection None = new(false, true, new Dictionary<string, FieldSelection>(StringComparer.Ordinal), new Dictionary<string, Selection>(StringComparer.Ordinal));

    /// <summary>A field of a field set by its GraphQL name: its key, or a renamed field's earlier key (a deprecated alias).</summary>
    private static FieldSchema? FindField(IFieldSet set, string name) =>
        set.FindField(name)
        ?? (set as ContentTypeSchema)?.Computed.FirstOrDefault(f => f.Key == name)
        ?? set.Fields.FirstOrDefault(f => f.EarlierKeys.Contains(name));

    /// <summary>The selection inside a field set (an entry or component type, or a plain object) from its collected fields.</summary>
    private static Selection FieldSet(Operation operation, IFieldSet set, List<(string Key, List<FieldNode> Nodes)> collected)
    {
        var fields = new Dictionary<string, FieldSelection>(StringComparer.Ordinal);
        foreach (var (_, nodes) in collected)
        {
            if (FindField(set, nodes[0].Name.Value) is not { } field)
            {
                continue;
            }
            var compiled = FieldSelectionOf(operation, set, field, nodes);
            fields[field.Key] = fields.TryGetValue(field.Key, out var other) ? FieldSelection.Merge(other, compiled) : compiled;
        }
        return new Selection(false, false, fields, new Dictionary<string, Selection>(StringComparer.Ordinal));
    }

    private static FieldSelection FieldSelectionOf(Operation operation, IFieldSet owner, FieldSchema field, List<FieldNode> nodes)
    {
        var schema = operation.Schema;
        switch (field.Kind)
        {
            case FieldKind.Object or FieldKind.Objects when field.Object is { } obj:
                return Nested(FieldSet(operation, obj, Collect(operation, Sets(nodes), _ => true)));
            case FieldKind.Component or FieldKind.Components:
            {
                var union = schema.UnionOf(OwnerKey(owner), field);
                var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
                foreach (var componentKey in field.Components)
                {
                    if (schema.Content.FindType(componentKey) is not { } component)
                    {
                        continue;
                    }
                    var name = schema.TypeName(componentKey);
                    var selection = FieldSet(operation, component, Collect(operation, Sets(nodes), t => t == name || t == union));
                    if (selection.Fields.Count > 0)
                    {
                        fragments[componentKey] = selection;
                    }
                }
                return Nested(new Selection(false, false, new Dictionary<string, FieldSelection>(StringComparer.Ordinal), fragments));
            }
            case FieldKind.Ref or FieldKind.Refs or FieldKind.Asset:
            {
                var presets = PresetsOf(operation, nodes);
                var targets = schema.Targets(field.Targets);
                return StubOnly(operation, nodes, field.Kind == FieldKind.Asset, targets)
                    ? new FieldSelection(null, null, presets)
                    : Expanded(EntrySelection(operation, nodes, targets), presets);
            }
            case FieldKind.Link:
            {
                var refs = Collect(operation, Sets(nodes), _ => true).Where(f => f.Nodes[0].Name.Value == "ref").SelectMany(f => f.Nodes).ToList();
                var targets = schema.Targets(field.Targets);
                return refs.Count == 0 || StubOnly(operation, refs, false, targets)
                    ? new FieldSelection(null, null, [])
                    : Expanded(EntrySelection(operation, refs, targets), []);
            }
            default:
                return new FieldSelection(null, null, []);
        }
    }

    // Unchecked, a field's sub-selection sits in both slots, as SelectParser.Parse leaves it; the engine's check moves it
    // into the slot the field's kind uses (Expand for references, Nested for objects and components).
    private static FieldSelection Nested(Selection inner) => new(inner, inner, []);

    private static FieldSelection Expanded(Selection inner, IReadOnlyList<string> presets) => new(inner, inner, presets);

    private static string OwnerKey(IFieldSet set) => set switch
    {
        ContentTypeSchema type => type.Key,
        ObjectSchema obj => obj.Name,
        _ => "",
    };

    /// <summary>The image presets asked for in an asset's <c>presets { … }</c>.</summary>
    private static IReadOnlyList<string> PresetsOf(Operation operation, List<FieldNode> nodes) =>
        [.. Collect(operation, Sets(nodes), _ => true).Where(f => f.Nodes[0].Name.Value == "presets")
            .SelectMany(f => Collect(operation, Sets(f.Nodes), _ => true)).Select(f => f.Nodes[0].Name.Value).Where(n => n != "__typename").Distinct(StringComparer.Ordinal)];

    /// <summary>The fields a reference stub carries (an asset's adds what an image needs): asking for no others keeps the reference a stub, as REST does.</summary>
    private static readonly HashSet<string> StubFields = new(StringComparer.Ordinal) { "__typename", "id", "sys" };

    private static readonly HashSet<string> AssetStubFields = new(StringComparer.Ordinal) { "__typename", "id", "sys", "url", "mediaType", "width", "height", "alt", "focalPoint", "presets" };

    private static readonly HashSet<string> StubSysFields = new(StringComparer.Ordinal) { "__typename", "title", "url", "locale" };

    private static bool StubOnly(Operation operation, List<FieldNode> nodes, bool asset, IReadOnlyList<ContentTypeSchema> targets)
    {
        var allowed = asset ? AssetStubFields : StubFields;
        foreach (var type in targets)
        {
            foreach (var (_, fields) in Collect(operation, Sets(nodes), t => operation.Schema.Applies(type, t)))
            {
                var field = fields[0].Name.Value;
                if (!allowed.Contains(field))
                {
                    return false;
                }
                if (field == "sys" && Collect(operation, Sets(fields), _ => true).Any(s => !StubSysFields.Contains(s.Nodes[0].Name.Value)))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Projecting the engine's REST-shaped results into the GraphQL response
    // ---------------------------------------------------------------------------------------------------------------

    private static JsonObject ProjectResolve(Operation operation, List<FieldNode> nodes, JsonObject body)
    {
        var kind = (string?)body["kind"];
        var redirect = kind == "redirect";
        var gone = kind == "gone";
        var typeName = redirect ? "Redirect" : gone ? "Gone" : "EntryRoute";
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == typeName || t == "ResolveResult"))
        {
            result[key] = fields[0].Name.Value switch
            {
                "__typename" => typeName,
                "location" => body["location"]?.DeepClone(),
                "status" => body["status"]?.DeepClone(),
                "locale" when redirect || gone => body["locale"]?.DeepClone(),
                "entry" when body["entry"] is JsonObject entry => ProjectEntry(operation, fields, entry),
                "route" when body["route"] is JsonObject route => ProjectPlain(operation, fields, route, "Route"),
                "breadcrumbs" when body["breadcrumbs"] is JsonArray crumbs => new JsonArray([.. crumbs.OfType<JsonObject>().Select(c => (JsonNode)ProjectBreadcrumb(operation, fields, c))]),
                _ => null,
            };
        }
        return result;
    }

    private static JsonObject ProjectBreadcrumb(Operation operation, List<FieldNode> nodes, JsonObject crumb)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), _ => true))
        {
            result[key] = fields[0].Name.Value switch
            {
                "__typename" => "Breadcrumb",
                "id" => crumb["id"]?.DeepClone(),
                "title" => crumb["sys"]?["title"]?.DeepClone(),
                "url" => crumb["sys"]?["url"]?.DeepClone(),
                "locale" => crumb["sys"]?["locale"]?.DeepClone(),
                _ => null,
            };
        }
        return result;
    }

    private static JsonObject ProjectConnection(Operation operation, List<FieldNode> nodes, string connection, JsonObject body)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == connection))
        {
            result[key] = fields[0].Name.Value switch
            {
                "__typename" => connection,
                "nodes" => new JsonArray([.. (body["items"] as JsonArray ?? []).OfType<JsonObject>().Select(item => ProjectEntry(operation, fields, item))]),
                "hits" => new JsonArray([.. (body["items"] as JsonArray ?? []).OfType<JsonObject>().Select(item => (JsonNode)ProjectHit(operation, fields, item))]),
                "totalCount" => body["total"]?.DeepClone(),
                "pageInfo" => ProjectPlain(operation, fields, new JsonObject { ["endCursor"] = body["next"]?.DeepClone(), ["hasNextPage"] = body["next"] is not null }, "PageInfo"),
                _ => null,
            };
        }
        return result;
    }

    /// <summary>Counts by a field's values: each value in the member of the union its kind has.</summary>
    private static JsonObject ProjectCounts(Operation operation, List<FieldNode> nodes, JsonObject body)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == SdlWriter.ValueCounts))
        {
            result[key] = fields[0].Name.Value switch
            {
                "__typename" => SdlWriter.ValueCounts,
                "items" => new JsonArray([.. (body["items"] as JsonArray ?? []).OfType<JsonObject>().Select(item => (JsonNode)ProjectCount(operation, fields, item))]),
                "more" => body["more"]?.DeepClone(),
                _ => null,
            };
        }
        return result;
    }

    private static JsonObject ProjectCount(Operation operation, List<FieldNode> nodes, JsonObject item)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == SdlWriter.ValueCount))
        {
            result[key] = fields[0].Name.Value switch
            {
                "__typename" => SdlWriter.ValueCount,
                "count" => item["count"]?.DeepClone(),
                "value" => ProjectCountedValue(operation, fields, item["value"]!),
                _ => null,
            };
        }
        return result;
    }

    private static JsonObject ProjectCountedValue(Operation operation, List<FieldNode> nodes, JsonNode value)
    {
        var (typeName, values) = value switch
        {
            JsonObject stub => (SdlWriter.CountedEntry, new JsonObject
            {
                ["id"] = stub["id"]?.DeepClone(), ["type"] = stub["type"]?.DeepClone(), ["title"] = stub["sys"]?["title"]?.DeepClone(), ["url"] = stub["sys"]?["url"]?.DeepClone(),
            }),
            _ => value.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.Number => (SdlWriter.CountedNumber, new JsonObject { ["number"] = value.DeepClone() }),
                System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => (SdlWriter.CountedBoolean, new JsonObject { ["boolean"] = value.DeepClone() }),
                _ => (SdlWriter.CountedString, new JsonObject { ["string"] = value.DeepClone() }),
            },
        };
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == typeName || t == SdlWriter.CountedValue))
        {
            var name = fields[0].Name.Value;
            result[key] = name == "__typename" ? typeName : values[name]?.DeepClone();
        }
        return result;
    }

    /// <summary>A search hit: REST's item is the entry, its snippet in <c>meta.snippet</c>.</summary>
    private static JsonObject ProjectHit(Operation operation, List<FieldNode> nodes, JsonObject item)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == "SearchHit"))
        {
            result[key] = fields[0].Name.Value switch
            {
                "__typename" => "SearchHit",
                "node" => ProjectEntry(operation, fields, item),
                "snippet" => item["meta"]?["snippet"] is JsonObject snippet ? ProjectSnippet(operation, fields, snippet) : null,
                _ => null,
            };
        }
        return result;
    }

    private static JsonObject ProjectSnippet(Operation operation, List<FieldNode> nodes, JsonObject snippet)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == "SearchSnippet"))
        {
            result[key] = fields[0].Name.Value switch
            {
                "__typename" => "SearchSnippet",
                "text" => snippet["text"]?.DeepClone(),
                "matches" => new JsonArray([.. (snippet["matches"] as JsonArray ?? []).OfType<JsonObject>().Select(m => (JsonNode)ProjectPlain(operation, fields, m, "SnippetMatch"))]),
                "section" => snippet["section"] is JsonObject section ? ProjectPlain(operation, fields, section, "SnippetSection") : null,
                _ => null,
            };
        }
        return result;
    }

    /// <summary>A tree page: REST's items are the entries with their <c>depth</c> and <c>hasChildren</c>.</summary>
    private static JsonObject ProjectTreeConnection(Operation operation, List<FieldNode> nodes, JsonObject body)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == "TreeConnection"))
        {
            result[key] = fields[0].Name.Value switch
            {
                "__typename" => "TreeConnection",
                "nodes" => new JsonArray([.. (body["items"] as JsonArray ?? []).OfType<JsonObject>().Select(item => (JsonNode)ProjectTreeItem(operation, fields, item))]),
                "pageInfo" => ProjectPlain(operation, fields, new JsonObject { ["endCursor"] = body["next"]?.DeepClone(), ["hasNextPage"] = body["next"] is not null }, "PageInfo"),
                "treeVersion" => body["treeVersion"]?.DeepClone(),
                _ => null,
            };
        }
        return result;
    }

    private static JsonObject ProjectTreeItem(Operation operation, List<FieldNode> nodes, JsonObject item)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == "TreeItem"))
        {
            result[key] = fields[0].Name.Value switch
            {
                "__typename" => "TreeItem",
                "entry" => ProjectEntry(operation, fields, item),
                "depth" => item["depth"]?.DeepClone(),
                "hasChildren" => item["hasChildren"]?.DeepClone(),
                _ => null,
            };
        }
        return result;
    }

    /// <summary>An object whose GraphQL fields are its JSON properties (a route, page info).</summary>
    private static JsonObject ProjectPlain(Operation operation, List<FieldNode> nodes, JsonObject value, string typeName)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == typeName))
        {
            var name = fields[0].Name.Value;
            result[key] = name == "__typename" ? typeName : value[name]?.DeepClone();
        }
        return result;
    }

    /// <summary>An entry (shaped, or a reference stub) as the GraphQL type its <c>type</c> names.</summary>
    private static JsonNode? ProjectEntry(Operation operation, List<FieldNode> nodes, JsonObject entry)
    {
        var schema = operation.Schema;
        var typeKey = (string?)entry["type"] ?? "";
        var type = schema.Content.FindType(typeKey);
        var typeName = schema.TypeName(typeKey);
        var values = entry["fields"] as JsonObject;
        var blob = values?["blob"] as JsonObject;
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => type is null ? t == "Entry" : schema.Applies(type, t)))
        {
            var name = fields[0].Name.Value;
            result[key] = name switch
            {
                "__typename" => typeName,
                "id" => entry["id"]?.DeepClone(),
                "locale" => entry["locale"]?.DeepClone(),
                "sys" => entry["sys"] is JsonObject sys ? ProjectSys(operation, fields, sys, entry["locale"]) : null,
                // An asset's file: on a stub at its top level, on an asset read whole in its blob value.
                "url" or "mediaType" or "width" or "height" or "focalPoint" when type?.Manifest.AssetKind is not null =>
                    entry.TryGetPropertyValue(name, out var top) ? top?.DeepClone() : blob?[name]?.DeepClone(),
                "alt" when type?.Manifest.AssetKind is not null && entry.ContainsKey("alt") => entry["alt"]?.DeepClone(),
                "presets" when type?.Manifest.AssetKind is not null => entry["presets"] is JsonObject presets ? ProjectPlain(operation, fields, presets, "ImagePresets") : null,
                _ when type is not null && FindField(type, name) is { } field => ProjectValue(operation, type, field, fields, values?[field.Key]),
                _ => null,
            };
        }
        return result;
    }

    /// <summary>
    /// An entry's <c>sys</c>. <c>locale</c> is the locale <c>url</c> is in: a stub's own (REST's <c>sys.locale</c>), or for
    /// an entry read whole its document's locale.
    /// </summary>
    private static JsonObject ProjectSys(Operation operation, List<FieldNode> nodes, JsonObject sys, JsonNode? entryLocale)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), _ => true))
        {
            var name = fields[0].Name.Value;
            result[key] = name switch
            {
                "__typename" => "Sys",
                // REST's { "nb": "/nb/…" } as a list of { locale, url }.
                "alternates" => new JsonArray([.. (sys["alternates"] as JsonObject ?? []).Select(a => (JsonNode)ProjectPlain(operation, fields,
                    new JsonObject { ["locale"] = a.Key, ["url"] = a.Value?.DeepClone() }, "Alternate"))]),
                "locale" => sys.TryGetPropertyValue("locale", out var own) ? own?.DeepClone() : sys["url"] is null ? null : entryLocale?.DeepClone(),
                _ => sys[name]?.DeepClone(),
            };
        }
        return result;
    }

    private static JsonNode? ProjectValue(Operation operation, IFieldSet owner, FieldSchema field, List<FieldNode> nodes, JsonNode? value)
    {
        if (value is null)
        {
            return field.IsList ? new JsonArray() : null;
        }
        switch (field.Kind)
        {
            case FieldKind.RichText:
                return ProjectPlain(operation, nodes, new JsonObject { ["json"] = value.DeepClone() }, "RichText");
            case FieldKind.Ref or FieldKind.Asset:
                return value is JsonObject target ? ProjectEntry(operation, nodes, target) : null;
            case FieldKind.Refs:
                return new JsonArray([.. (value as JsonArray ?? []).OfType<JsonObject>().Select(t => ProjectEntry(operation, nodes, t))]);
            case FieldKind.Link when value is JsonObject link:
            {
                var result = new JsonObject();
                foreach (var (key, fields) in Collect(operation, Sets(nodes), _ => true))
                {
                    var name = fields[0].Name.Value;
                    result[key] = name switch
                    {
                        "__typename" => "Link",
                        "ref" => link["ref"] is JsonObject linked ? ProjectEntry(operation, fields, linked) : null,
                        _ => link[name]?.DeepClone(),
                    };
                }
                return result;
            }
            case FieldKind.Object when field.Object is { } obj && value is JsonObject values:
                return ProjectObject(operation, obj, nodes, values, null);
            case FieldKind.Objects when field.Object is { } obj && value is JsonArray items:
                return new JsonArray([.. items.OfType<JsonObject>().Select(i => (JsonNode)ProjectObject(operation, obj, nodes, i["fields"] as JsonObject ?? [], i["key"]?.DeepClone()))]);
            case FieldKind.Component when value is JsonObject component:
                return ProjectComponent(operation, owner, field, nodes, component);
            case FieldKind.Components when value is JsonArray components:
                return new JsonArray([.. components.OfType<JsonObject>().Select(c => (JsonNode?)ProjectComponent(operation, owner, field, nodes, c))]);
            default:
                return value.DeepClone();
        }
    }

    private static JsonObject ProjectObject(Operation operation, ObjectSchema obj, List<FieldNode> nodes, JsonObject values, JsonNode? itemKey)
    {
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), _ => true))
        {
            var name = fields[0].Name.Value;
            result[key] = name switch
            {
                "__typename" => operation.Schema.ObjectName(obj.Name),
                "key" => itemKey,
                _ when FindField(obj, name) is { } field => ProjectValue(operation, obj, field, fields, values[field.Key]),
                _ => null,
            };
        }
        return result;
    }

    private static JsonObject ProjectComponent(Operation operation, IFieldSet owner, FieldSchema field, List<FieldNode> nodes, JsonObject component)
    {
        var schema = operation.Schema;
        var typeKey = (string?)component["type"] ?? "";
        var type = schema.Content.FindType(typeKey);
        var typeName = schema.TypeName(typeKey);
        var union = schema.UnionOf(OwnerKey(owner), field);
        var values = component["fields"] as JsonObject;
        var result = new JsonObject();
        foreach (var (key, fields) in Collect(operation, Sets(nodes), t => t == typeName || t == union))
        {
            var name = fields[0].Name.Value;
            result[key] = name switch
            {
                "__typename" => typeName,
                "key" => component["key"]?.DeepClone(),
                _ when type is not null && FindField(type, name) is { } inner => ProjectValue(operation, type, inner, fields, values?[inner.Key]),
                _ => null,
            };
        }
        return result;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Errors
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A problem the engine raised for a root field, as a GraphQL error with the problem's code, reason and hint.</summary>
    private static JsonObject ProblemError(Problem problem, string path, FieldNode field)
    {
        var error = new JsonObject { ["message"] = problem.Detail ?? problem.Title };
        if (field.Location is { } location)
        {
            error["locations"] = new JsonArray(new JsonObject { ["line"] = location.Line, ["column"] = location.Column });
        }
        error["path"] = new JsonArray(path);
        // A restricted direct read (docs/spec/09-security.md#visibility) says so in its code, with the visibility it needs.
        var restricted = problem.Reason == "restricted";
        var extensions = new JsonObject
        {
            ["code"] = restricted ? "restricted" : problem.Code.WireName(),
            ["reason"] = problem.Reason,
            ["status"] = problem.Status,
            ["hint"] = problem.Hint,
        };
        if (restricted && problem.Extensions?["visibility"] is { } visibility)
        {
            extensions["visibility"] = visibility.DeepClone();
        }
        error["extensions"] = extensions;
        return error;
    }
}

/// <summary>
/// A GraphQL error the layer itself raises (not the engine's problem): a GraphQL error with <c>locations</c> and
/// <c>extensions</c> (<c>code</c>, a typed <c>reason</c> from the reason catalog, a <c>hint</c>).
/// </summary>
internal sealed class GraphQLError(string message, string reason, string code = "usage") : Exception(message)
{
    public string Reason { get; } = reason;

    public string Code { get; } = code;

    public string? Hint { get; private set; }

    public List<(int Line, int Column)> Locations { get; } = [];

    public GraphQLError At(HotChocolate.Language.Location? location)
    {
        if (location is { } at && Locations.Count == 0)
        {
            Locations.Add((at.Line, at.Column));
        }
        return this;
    }

    public GraphQLError WithHint(string hint)
    {
        Hint = hint;
        return this;
    }

    public JsonObject ToJson(string? path = null)
    {
        var error = new JsonObject { ["message"] = Message };
        if (Locations.Count > 0)
        {
            error["locations"] = new JsonArray([.. Locations.Select(l => (JsonNode)new JsonObject { ["line"] = l.Line, ["column"] = l.Column })]);
        }
        if (path is not null)
        {
            error["path"] = new JsonArray(path);
        }
        var extensions = new JsonObject { ["code"] = Code, ["reason"] = Reason };
        if (Hint is not null)
        {
            extensions["hint"] = Hint;
        }
        error["extensions"] = extensions;
        return error;
    }
}

/// <summary>
/// A concurrent cache bounded by count and by weight (what its entries are estimated to hold): when an entry would take it
/// past either, it starts over. Entries are never stale (trusted documents are content-addressed), so starting over only
/// costs a reload.
/// </summary>
internal sealed class BoundedCache<TKey, TValue>(int maxCount, long maxWeight, IEqualityComparer<TKey>? comparer = null) where TKey : notnull
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<TKey, TValue> _entries = new(comparer);
    private readonly Lock _gate = new();
    private long _weight;

    public int Count => _entries.Count;

    public long Weight => Interlocked.Read(ref _weight);

    public bool TryGetValue(TKey key, out TValue value) => _entries.TryGetValue(key, out value!);

    public void Add(TKey key, TValue value, long weight)
    {
        if (weight > maxWeight)
        {
            return; // never kept: it alone would fill the cache
        }
        lock (_gate)
        {
            if (_entries.ContainsKey(key))
            {
                return;
            }
            if (_entries.Count >= maxCount || _weight + weight > maxWeight)
            {
                _entries.Clear();
                _weight = 0;
            }
            _entries[key] = value;
            _weight += weight;
        }
    }
}

