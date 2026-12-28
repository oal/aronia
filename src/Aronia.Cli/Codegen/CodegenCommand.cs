using System.CommandLine;
using System.Text.Json.Nodes;
using Aronia.Cli.Config;
using Aronia.Cli.Manifest;
using Aronia.Cli.Output;

namespace Aronia.Cli.Codegen;

/// <summary>The result of <c>aronia codegen</c>, as the envelope's <c>data</c>.</summary>
/// <param name="Output">The generated module's path.</param>
/// <param name="Changed">Whether the file's content changed (with <c>--check</c>: whether it would change).</param>
/// <param name="Manifest">Where the manifest came from.</param>
/// <param name="Hash">The manifest's hash.</param>
/// <param name="Types">The content types' keys.</param>
internal sealed record CodegenResult(string Output, bool Changed, ManifestOrigin Manifest, string Hash, IReadOnlyList<string> Types)
{
    /// <summary>GraphQL's outputs, when written (<c>--graphql</c>, <c>--graphql-documents</c> or <c>codegen.graphql</c>).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("graphql")]
    public GraphQLCodegenResult? GraphQL { get; init; }
}

/// <summary>What codegen wrote for GraphQL: the introspection module, and the trusted documents with their manifest.</summary>
/// <param name="Introspection">The introspection module's path (for gql.tada).</param>
/// <param name="Documents">The trusted documents module's path, when documents were extracted.</param>
/// <param name="Manifest">The trusted-document manifest's path (what <c>aronia graphql register</c> sends).</param>
/// <param name="Operations">Each trusted document's operation name and id.</param>
/// <param name="Changed">The outputs whose content changed (with <c>--check</c>: would change).</param>
internal sealed record GraphQLCodegenResult(string Introspection, string? Documents, string? Manifest, IReadOnlyList<TrustedDocumentInfo> Operations, IReadOnlyList<string> Changed);

/// <summary>A trusted document in codegen's result.</summary>
internal sealed record TrustedDocumentInfo(string Operation, string Id);

/// <summary>
/// <c>aronia codegen</c>: reads the schema manifest (a file, or a host's Query API with <c>--from</c>) and writes the
/// TypeScript module (docs/spec/07-frontend.md#codegen). It needs no running host when the manifest is at hand.
/// </summary>
internal static class CodegenCommand
{
    public const string DefaultOutput = "src/aronia.gen.ts";

    /// <summary>The introspection module (gql.tada), beside the output.</summary>
    public const string IntrospectionFile = "aronia.introspection.gen.ts";

    /// <summary>The trusted documents module (the client's <c>documents</c>), beside the output.</summary>
    public const string DocumentsFile = "aronia.documents.gen.ts";

    /// <summary>The trusted-document manifest (<c>aronia graphql register</c>), beside the output.</summary>
    public const string ManifestFile = "aronia.documents.json";

    public static Command Create(CliContext context, Func<CliOutput> output)
    {
        var manifest = new Option<string?>("--manifest", "-m")
        {
            Description = "The schema manifest (aronia.schema.json). Default: the model project's manifest from aronia.json.",
            HelpName = "file",
        };
        var from = new Option<string?>("--from")
        {
            Description = "Read the manifest from a running host instead: an environment name from aronia.json, or the host's base URL.",
            HelpName = "environment|url",
        };
        var outPath = new Option<string?>("--out", "-o")
        {
            Description = $"Where to write the module. Default: codegen.output from aronia.json, else {DefaultOutput}.",
            HelpName = "file",
        };
        var watch = new Option<bool>("--watch", "-w") { Description = "Regenerate whenever the manifest file changes." };
        var check = new Option<bool>("--check") { Description = "Write nothing; fail with exit code 5 when the module is out of date (for CI)." };
        var graphql = new Option<bool>("--graphql")
        {
            Description = $"Also write {IntrospectionFile} beside the module: the GraphQL schema's introspection for gql.tada (on with codegen.graphql in aronia.json).",
        };
        var documents = new Option<string[]>("--graphql-documents")
        {
            Description = $"Extract the GraphQL documents in these files (a glob; repeat it) as trusted documents: writes {DocumentsFile} (the client's) and {ManifestFile} (aronia graphql register's) beside the module. Default: codegen.graphql.documents in aronia.json.",
            HelpName = "glob",
            AllowMultipleArgumentsPerToken = true,
        };

        var command = new Command("codegen", "Generate aronia.gen.ts (types, the Schema interface, the runtime schema) from the schema manifest, and GraphQL's introspection and trusted documents.")
        {
            manifest, from, outPath, watch, check, graphql, documents,
        };
        command.SetAction((parse, cancellationToken) => CliRunner.RunAsync(output(), async () =>
        {
            var options = new CodegenOptions(parse.GetValue(manifest), parse.GetValue(from), parse.GetValue(outPath), parse.GetValue(watch), parse.GetValue(check))
            {
                GraphQL = parse.GetValue(graphql),
                Documents = parse.GetValue(documents) ?? [],
            };
            return await RunAsync(context, output(), options, cancellationToken).ConfigureAwait(false);
        }, cancellationToken));
        return command;
    }

    internal sealed record CodegenOptions(string? Manifest, string? From, string? Out, bool Watch, bool Check)
    {
        public bool GraphQL { get; init; }

        public IReadOnlyList<string> Documents { get; init; } = [];
    }

    /// <summary>What to write for GraphQL: nothing (null), the introspection, and the documents of these globs.</summary>
    private sealed record GraphQLPlan(IReadOnlyList<string> Globs, IReadOnlyList<string> Display);

    private abstract record Source;

    private sealed record FileSource(string Path) : Source;

    private sealed record HostSource(Uri BaseUrl) : Source;

    internal static async Task<int> RunAsync(CliContext context, CliOutput output, CodegenOptions options, CancellationToken cancellationToken)
    {
        if (options.Manifest is not null && options.From is not null)
        {
            throw Usage("conflictingOptions", "Pass either --manifest or --from, not both.");
        }
        if (options.Watch && options.Check)
        {
            throw Usage("conflictingOptions", "--watch and --check can't be combined.");
        }

        // aronia.json is read only when an option is left to it, so --manifest with --out works anywhere, even
        // beside a broken aronia.json.
        var needsConfig = options.Out is null || options.Manifest is null && (options.From is null || !IsHttpUrl(options.From));
        var config = needsConfig ? ProjectConfig.Find(context) : null;
        // GraphQL's outputs: asked for on the command line, or configured (codegen.graphql) when the command line names no documents.
        GraphQLPlan? graphql = null;
        if (options.Documents.Count > 0)
        {
            graphql = new GraphQLPlan([.. options.Documents.Select(context.ResolvePath)], options.Documents);
        }
        else if (options.GraphQL || config?.GraphQL == true)
        {
            graphql = new GraphQLPlan(config?.GraphQLDocuments ?? [], [.. (config?.GraphQLDocuments ?? []).Select(context.Display)]);
        }
        var target = options.Out is not null ? context.ResolvePath(options.Out) : config?.CodegenOutput ?? context.ResolvePath(DefaultOutput);
        var source = ChooseSource(context, output, config, options);
        if (source is HostSource)
        {
            await WarnHostVersionAsync(context, output, options.From!, cancellationToken).ConfigureAwait(false);
        }

        if (options.Watch)
        {
            if (source is not FileSource file)
            {
                throw Usage("conflictingOptions", "--watch needs a manifest file; it can't watch a host.",
                    "Build the model project locally, or run codegen again after the host's schema changes.");
            }
            return await WatchAsync(context, output, file.Path, target, graphql, cancellationToken).ConfigureAwait(false);
        }

        var result = await GenerateAsync(context, source, target, options.Check, graphql, cancellationToken).ConfigureAwait(false);
        if (options.Check && (result.Changed || result.GraphQL?.Changed.Count > 0))
        {
            throw new CliProblemException(new CliProblem("conflict", "generatedStale",
                result.Changed ? $"{result.Output} is out of date with the schema manifest ({Short(result.Hash)})." : $"{string.Join(", ", result.GraphQL!.Changed)} {(result.GraphQL.Changed.Count == 1 ? "is" : "are")} out of date with the manifest or the GraphQL documents.",
                Hint: $"Run {Invocation.Prefix} codegen and commit the result.",
                Fix: Invocation.Fix("codegen"),
                Details: new JsonObject { ["output"] = result.Output, ["hash"] = result.Hash }));
        }
        Report(output, result, options.Check);
        return ExitCodes.Ok;
    }

    /// <summary>Warns on stderr when the host's version differs from the CLI's; a host that doesn't answer its version leaves codegen working.</summary>
    private static async Task WarnHostVersionAsync(CliContext context, CliOutput output, string from, CancellationToken cancellationToken)
    {
        try
        {
            using var connection = Host.Connection.Open(context, output, from);
            var version = await connection.HostVersionAsync(cancellationToken).ConfigureAwait(false);
            if (Host.Connection.VersionWarning(version ?? "") is { } warning)
            {
                context.Say("warning: " + warning);
            }
        }
        catch (CliProblemException)
        {
            // Not signed in, or the host doesn't answer /meta: codegen still reads the schema.
        }
        catch (HttpRequestException)
        {
        }
        catch (System.Text.Json.JsonException)
        {
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The question timed out: codegen still reads the schema.
        }
    }

    private static Source ChooseSource(CliContext context, CliOutput output, ProjectConfig? config, CodegenOptions options)
    {
        if (options.Manifest is not null)
        {
            return new FileSource(context.ResolvePath(options.Manifest));
        }
        if (options.From is { } from)
        {
            if (config is not null && config.Environments.TryGetValue(from, out var url))
            {
                output.Environment = new EnvironmentInfo(from, null);
                return new HostSource(url);
            }
            if (IsHttpUrl(from))
            {
                return new HostSource(new Uri(from));
            }
            var known = config?.Environments.Keys.Order(StringComparer.Ordinal).ToList() ?? [];
            var suggestion = Suggestions.Closest(from, known);
            throw new CliProblemException(new CliProblem("usage", "unknownEnvironment",
                config is null
                    ? $"'{from}' isn't a URL, and there is no aronia.json to look it up in."
                    : $"'{from}' isn't an environment in {context.Display(config.Path)} or an http(s) URL.",
                Hint: suggestion is not null ? $"Did you mean '{suggestion}'?" : known.Count > 0 ? $"The environments are: {string.Join(", ", known)}." : "Pass the host's base URL, such as http://localhost:5180.",
                Fix: suggestion is not null ? Invocation.Fix($"codegen --from {suggestion}") : null,
                Details: new JsonObject { ["environments"] = new JsonArray([.. known.Select(k => (JsonNode)k)]) }));
        }
        if (config?.ManifestPath is { } configured)
        {
            return new FileSource(configured);
        }
        throw new CliProblemException(new CliProblem("not_found", "manifestNotFound",
            "No schema manifest to read: there is no aronia.json with a \"model\", and no --manifest or --from.",
            Hint: "Pass --manifest path/to/aronia.schema.json, read from a host with --from http://localhost:5180, or add aronia.json at the project root.",
            Fix: Invocation.Fix("codegen --manifest aronia.schema.json")));
    }

    private static async Task<CodegenResult> GenerateAsync(CliContext context, Source source, string target, bool check, GraphQLPlan? graphql, CancellationToken cancellationToken)
    {
        var loaded = source switch
        {
            FileSource file => ManifestLoader.FromFile(file.Path, context),
            HostSource host => await ManifestLoader.FromHostAsync(host.BaseUrl, context, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException(),
        };
        var code = TypeScriptGenerator.Generate(loaded.Manifest);
        var changed = await WriteIfChangedAsync(target, code, check, cancellationToken).ConfigureAwait(false);
        return new CodegenResult(context.Display(target), changed, loaded.Origin, loaded.Manifest.Hash!, [.. loaded.Manifest.Types.Select(t => t.Key)])
        {
            GraphQL = graphql is null ? null : await GenerateGraphQLAsync(context, loaded, target, check, graphql, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>Writes a generated file when its content changed (not with <paramref name="check"/>); whether it did (or would).</summary>
    private static async Task<bool> WriteIfChangedAsync(string path, string content, bool check, CancellationToken cancellationToken)
    {
        var current = File.Exists(path) ? (await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)).Replace("\r\n", "\n", StringComparison.Ordinal) : null;
        var changed = current != content;
        if (changed && !check)
        {
            await WriteAtomicallyAsync(path, content, cancellationToken).ConfigureAwait(false);
        }
        return changed;
    }

    /// <summary>
    /// GraphQL's outputs beside the module: the introspection (from the SDL the schema writer gives for the manifest, the
    /// schema the host serves), and with globs the trusted documents (the client's module and the manifest to register).
    /// </summary>
    private static async Task<GraphQLCodegenResult> GenerateGraphQLAsync(CliContext context, LoadedManifest loaded, string target, bool check, GraphQLPlan plan,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(target)!;
        var sdl = Aronia.GraphQL.Sdl.SdlWriter.Write(loaded.Text);
        if (sdl.Errors.Count > 0)
        {
            throw new CliProblemException(new CliProblem("usage", "badManifest", $"The manifest's GraphQL schema can't be written: {string.Join("; ", sdl.Errors)}.",
                Hint: "Build the model project: it reports the names that collide (ARN0027)."));
        }
        var changed = new List<string>();
        var introspection = Path.Combine(directory, IntrospectionFile);
        if (await WriteIfChangedAsync(introspection, GraphQLIntrospectionWriter.Module(sdl.Sdl, loaded.Manifest.Hash!), check, cancellationToken).ConfigureAwait(false))
        {
            changed.Add(context.Display(introspection));
        }
        if (plan.Globs.Count == 0)
        {
            return new GraphQLCodegenResult(context.Display(introspection), null, null, [], changed);
        }
        var files = plan.Globs.SelectMany(g => GraphQLDocuments.Glob(context.WorkingDirectory, g)).Distinct(StringComparer.Ordinal).ToList();
        var documents = GraphQLDocuments.Extract(files, context.Display);
        var module = Path.Combine(directory, DocumentsFile);
        var manifest = Path.Combine(directory, ManifestFile);
        if (await WriteIfChangedAsync(module, GraphQLDocuments.Module(documents, plan.Display), check, cancellationToken).ConfigureAwait(false))
        {
            changed.Add(context.Display(module));
        }
        if (await WriteIfChangedAsync(manifest, GraphQLDocuments.Manifest(documents), check, cancellationToken).ConfigureAwait(false))
        {
            changed.Add(context.Display(manifest));
        }
        return new GraphQLCodegenResult(context.Display(introspection), context.Display(module), context.Display(manifest),
            [.. documents.Select(d => new TrustedDocumentInfo(d.Operation, d.Id))], changed);
    }

    private static void Report(CliOutput output, CodegenResult result, bool check)
    {
        var types = result.Types.Count == 1 ? "1 type" : $"{result.Types.Count} types";
        var verb = check ? "Up to date:" : result.Changed ? "Wrote" : "Unchanged:";
        var text = $"{verb} {result.Output} ({types}, manifest {Short(result.Hash)} from {result.Manifest.Location})";
        if (result.GraphQL is { } graphql)
        {
            text += $"\n{(check ? "Up to date:" : graphql.Changed.Count > 0 ? "Wrote" : "Unchanged:")} {graphql.Introspection}" +
                (graphql.Documents is null ? "" : $", {graphql.Documents} and {graphql.Manifest} ({graphql.Operations.Count} trusted document{(graphql.Operations.Count == 1 ? "" : "s")}: {string.Join(", ", graphql.Operations.Select(o => o.Operation))})");
        }
        output.Result(result, CliJsonContext.Default.CodegenResult, text);
    }

    private static async Task<int> WatchAsync(CliContext context, CliOutput output, string manifestPath, string target, GraphQLPlan? graphql, CancellationToken cancellationToken)
    {
        var source = new FileSource(manifestPath);

        // The watcher starts before the first run, so a change made while it runs isn't missed. It watches the
        // manifest's directory, which must exist (the file itself may appear later, when the model is built).
        var directory = Path.GetDirectoryName(manifestPath)!;
        if (!Directory.Exists(directory))
        {
            throw new CliProblemException(new CliProblem("not_found", "manifestNotFound",
                $"Can't watch {context.Display(manifestPath)}: the directory {context.Display(directory)} doesn't exist.",
                Hint: "Point --manifest (or \"model\" in aronia.json) at the content-model project's aronia.schema.json."));
        }
        var signal = new SemaphoreSlim(0);
        using var watcher = new FileSystemWatcher(directory, Path.GetFileName(manifestPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
        };
        void OnChange(object? sender, FileSystemEventArgs e) => signal.Release();
        watcher.Changed += OnChange;
        watcher.Created += OnChange;
        watcher.Renamed += (s, e) => signal.Release();
        watcher.EnableRaisingEvents = true;
        await GenerateOnceAsync().ConfigureAwait(false);
        output.Note($"Watching {context.Display(manifestPath)}. Press Ctrl+C to stop.");

        while (true)
        {
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(context.WatchDebounce, cancellationToken).ConfigureAwait(false);
            while (signal.CurrentCount > 0)
            {
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            await GenerateOnceAsync().ConfigureAwait(false);
        }

        // A failed regeneration is reported and the watch goes on: the next save may fix it.
        async Task GenerateOnceAsync()
        {
            try
            {
                var result = await GenerateAsync(context, source, target, check: false, graphql, cancellationToken).ConfigureAwait(false);
                if (result.Changed || result.GraphQL?.Changed.Count > 0 || output.IsJson)
                {
                    Report(output, result, check: false);
                }
            }
            catch (CliProblemException e)
            {
                output.Problem(e.Problem);
            }
            catch (IOException e)
            {
                output.Problem(new CliProblem("unavailable", "fileBusy", $"Couldn't read {context.Display(manifestPath)}: {e.Message}", Hint: "It is retried on the next change."));
            }
        }
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https";

    /// <summary>
    /// Writes through a temporary file in the same directory and a rename, so a dev server or watcher never reads a
    /// half-written module.
    /// </summary>
    private static async Task WriteAtomicallyAsync(string target, string content, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, content, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string Short(string hash) => hash.Length > 15 ? hash[..15] + "…" : hash;

    private static CliProblemException Usage(string reason, string message, string? hint = null) =>
        new(new CliProblem("usage", reason, message, hint));
}
