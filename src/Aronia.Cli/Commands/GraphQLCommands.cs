using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Codegen;
using Aronia.Cli.Config;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>aronia graphql</c>: trusted documents (docs/spec/06-api.md#graphql). <c>register</c> sends the manifest
/// <c>aronia codegen --graphql-documents</c> wrote (or GraphQL Codegen's or gql.tada's persisted documents) to the host
/// with <c>graphql.registerDocuments</c>, before the front end that sends their ids is deployed; <c>ls</c> lists them,
/// each checked against the schema the host serves now.
/// </summary>
internal static class GraphQLCommands
{
    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        var file = new Argument<string?>("manifest")
        {
            Description = $"The trusted-document manifest ({{ \"<sha256>\": \"<document>\" }}). Default: {CodegenCommand.ManifestFile} beside codegen.output in aronia.json.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var register = new Command("register", "Register trusted documents with the host (graphql.registerDocuments): each is checked against its schema and stored by the SHA-256 of its text; registering one again changes nothing.") { file };
        var write = Common.WriteOptions.Add(register);
        Verb.Connected(register, context, output, async (parse, connection, ct) =>
        {
            var path = parse.GetValue(file) is { } given ? context.ResolvePath(given) : DefaultManifest(context);
            var documents = Read(context, path);
            var created = 0;
            var unchanged = 0;
            var items = new JsonArray();
            // One call per 500 documents (the operation's cap); each is idempotent, so a retry after a failure is safe.
            foreach (var chunk in documents.Chunk(500))
            {
                var input = new JsonObject { ["documents"] = new JsonArray([.. chunk.Select(d => (JsonNode)d)]) };
                var data = (await Exec.RunAsync(connection, "graphql.registerDocuments", input, write.From(parse), ct).ConfigureAwait(false)).Data;
                created += (int?)data?["created"] ?? 0;
                unchanged += (int?)data?["unchanged"] ?? 0;
                foreach (var item in data?["items"]?.AsArray() ?? [])
                {
                    items.Add(item?.DeepClone());
                }
            }
            var result = new JsonObject { ["manifest"] = context.Display(path), ["created"] = created, ["unchanged"] = unchanged, ["items"] = items };
            var verb = output().DryRun ? "Would register" : "Registered";
            return Exec.Print(output(), result, text: $"{verb} {created} new trusted document{(created == 1 ? "" : "s")} ({unchanged} already registered) from {context.Display(path)}.");
        });

        var text = new Option<bool>("--with-text") { Description = "Include each document's text." };
        var limit = new Option<int?>("--limit") { Description = "At most this many (default 50).", HelpName = "n" };
        var after = new Option<string?>("--after") { Description = "The next page: the 'next' of the previous one.", HelpName = "cursor" };
        var list = new Command("ls", "List the trusted documents, newest first, each checked against the schema the host serves now (graphql.listDocuments): one a schema change broke shows invalid.") { text, limit, after };
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            if (parse.GetValue(text))
            {
                input["text"] = true;
            }
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            ContentCommands.Put(input, "after", parse.GetValue(after));
            var data = (await Exec.RunAsync(connection, "graphql.listDocuments", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var lines = (data?["items"]?.AsArray() ?? []).Select(d =>
                $"{d?["id"]}  {string.Join(", ", d?["operations"]?.AsArray().Select(o => (string?)o) ?? []),-30} {((bool?)d?["valid"] == true ? "valid" : $"invalid: {d?["problem"]}")}").ToList();
            if (data?["next"] is JsonNode next)
            {
                lines.Add($"(more: --after {next})");
            }
            return Exec.Print(output(), data, text: lines.Count == 0 ? "No trusted documents." : string.Join("\n", lines));
        });

        yield return new Command("graphql", "GraphQL's trusted documents: register the front end's documents with the host, and list them.") { register, list };
    }

    private static string DefaultManifest(CliContext context)
    {
        var config = ProjectConfig.Find(context);
        var output = config?.CodegenOutput ?? context.ResolvePath(CodegenCommand.DefaultOutput);
        return Path.Combine(Path.GetDirectoryName(output)!, CodegenCommand.ManifestFile);
    }

    /// <summary>
    /// The documents of a manifest: an object of id to text (aronia codegen's; GraphQL Codegen's and gql.tada's persisted
    /// documents, whose ids may carry <c>sha256:</c>). Each id must be its text's SHA-256, since that is what the host
    /// stores it under and the front end sends.
    /// </summary>
    internal static IReadOnlyList<string> Read(CliContext context, string path)
    {
        if (!File.Exists(path))
        {
            throw new CliProblemException(new CliProblem("not_found", "manifestNotFound", $"There is no trusted-document manifest at {context.Display(path)}.",
                Hint: $"Run {Invocation.Prefix} codegen with --graphql-documents (or codegen.graphql.documents in aronia.json) first, or name the manifest."));
        }
        JsonObject manifest;
        try
        {
            manifest = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException("It isn't a JSON object.");
        }
        catch (JsonException e)
        {
            throw new CliProblemException(new CliProblem("usage", "badManifest", $"{context.Display(path)} isn't a trusted-document manifest: {e.Message}",
                Hint: "It is a JSON object of each document's SHA-256 to its text, as aronia codegen writes it."));
        }
        var documents = new List<string>();
        foreach (var (key, value) in manifest)
        {
            var id = key.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? key[7..] : key;
            if (value is not JsonValue v || !v.TryGetValue<string>(out var document))
            {
                throw new CliProblemException(new CliProblem("usage", "badManifest", $"{context.Display(path)}: '{key}' isn't a document's text.",
                    Hint: "Each member is a document's SHA-256 and its text."));
            }
            if (!string.Equals(id, GraphQLDocuments.Id(document), StringComparison.OrdinalIgnoreCase))
            {
                throw new CliProblemException(new CliProblem("usage", "badManifest", $"{context.Display(path)}: '{key}' isn't the SHA-256 of its document.",
                    Hint: $"The host stores a document by the SHA-256 of its text and the client sends that: regenerate the manifest ({Invocation.Prefix} codegen) rather than editing it."));
            }
            documents.Add(document);
        }
        return documents;
    }
}
