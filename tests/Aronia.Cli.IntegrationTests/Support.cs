using Aronia.Media.NetVips;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Example.Model;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.Statistics;

namespace Aronia.Cli.IntegrationTests;

internal static class Repo
{
    public static string Root { get; } = FindRoot();

    public static string PathOf(params string[] parts) => Path.Combine([Root, .. parts]);

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Can't find the repository root (Aronia.slnx).");
    }
}

internal static class SampleHost
{
    // One folder for the run's hosts: each blob's file has a key of its own.
    private static readonly string Blobs = MakeBlobs();

    private static string MakeBlobs()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-test-blobs-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        };
        return folder;
    }

    /// <summary>A host for the sample model and both its sites, as the sample host serves them, with the sample module's operation and the statistics module.</summary>
    public static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null, bool listen = false, bool module = true) =>
        StartAsync<ExampleModel>(configuration, listen, module);

    /// <summary>The same for another model of the sample's sites.</summary>
    public static Task<AroniaTestHost> StartAsync<TModel>(IReadOnlyDictionary<string, string?>? configuration = null, bool listen = false, bool module = true)
        where TModel : IContentModel =>
        AroniaTestHost.StartAsync<TModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(Blobs).UseNetVips();
            if (module)
            {
                cms.AddOperations(SampleModuleOperations.Descriptors, SampleModuleOperations.AddHandlers, SampleModuleJsonContext.Default).AddStatistics();
            }
        }, configuration: configuration, listen: listen);
}

/// <summary>A CLI run's outcome: its exit code, stdout's last JSON envelope (when there is one), and both streams.</summary>
internal sealed record CliRun(int Exit, string Out, string Error, byte[]? RawOutput = null)
{
    /// <summary>The bytes written to standard output as raw output (a file streamed to it).</summary>
    public byte[] Raw => RawOutput ?? [];

    public JsonObject Envelope => JsonNode.Parse(Out.Trim().Split('\n')[^1])!.AsObject();

    public JsonNode? Data => Envelope["data"];

    public JsonObject Problem => Envelope["error"]!.AsObject();

    public CliRun Ok()
    {
        Assert.True(Exit == 0, $"exit {Exit}\nstdout: {Out}\nstderr: {Error}");
        return this;
    }
}

/// <summary>
/// Runs the CLI in process against a test host: its own config folder (credentials), a working directory, environment
/// variables the test chooses (none of the machine's leak in), and HTTP through the host's handler.
/// </summary>
internal sealed class CliSession : IDisposable
{
    private readonly AroniaTestHost _host;

    public CliSession(AroniaTestHost host, string? workingDirectory = null, bool agent = false)
    {
        _host = host;
        Home = Directory.CreateTempSubdirectory("aronia-cli-").FullName;
        WorkingDirectory = workingDirectory ?? Home;
        Variables["ARONIA_CONFIG_DIR"] = Path.Combine(Home, "config");
        Variables["HOME"] = Home;
        Variables["ARONIA_AGENT"] = agent ? "1" : "0";
        if (workingDirectory is null)
        {
            File.WriteAllText(Path.Combine(Home, "aronia.json"), """{ "environments": { "local": { "url": "http://localhost" } } }""");
        }
    }

    public string Home { get; }

    public string WorkingDirectory { get; set; }

    public Dictionary<string, string> Variables { get; } = new(StringComparer.Ordinal);

    public string ConfigDirectory => Variables["ARONIA_CONFIG_DIR"];

    public bool Agent
    {
        get => Variables["ARONIA_AGENT"] == "1";
        set => Variables["ARONIA_AGENT"] = value ? "1" : "0";
    }

    public string Input { get; set; } = "";

    /// <summary>Whether the CLI runs as if a person were at a terminal: text output, and questions read from <see cref="Input"/>.</summary>
    public bool Interactive { get; set; }

    /// <summary>How long a stdio MCP confirmation question waits in a run of this session.</summary>
    public TimeSpan ConfirmationTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Every request the CLI sent, as method and path with its query, marked when it is a dry run.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>The browser the CLI opens for a browser sign-in (null: the CLI's own, which tests never want).</summary>
    public Func<string, bool> Browser { get; set; } = _ => false;

    /// <summary>How the CLI waits (polling, retries): at once by default.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>What the CLI thinks it was started as (a native binary, or the dotnet tool host).</summary>
    public string ProcessPath { get; set; } = "/usr/local/bin/aronia";

    /// <summary>Wraps the host's HTTP handler, so a test can fail or answer one request itself.</summary>
    public Func<HttpMessageHandler, HttpMessageHandler>? WrapHandler { get; set; }

    private StringWriter? _stderr;
    private TextWriter? _error;

    /// <summary>What the running command has written to stderr so far (a device sign-in's code, for a test to enter).</summary>
    public string ErrorSoFar()
    {
        if (_error is not { } error)
        {
            return "";
        }
        lock (error)
        {
            return _stderr!.ToString();
        }
    }

    public async Task<CliRun> RunAsync(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var error = TextWriter.Synchronized(stderr);
        (_stderr, _error) = (stderr, error);
        using var raw = new MemoryStream();
        var context = CreateContext(stdout, error, openOutput: () => raw);
        var exit = await AroniaCli.RunAsync(args, context, TestContext.Current.CancellationToken);
        return new CliRun(exit, stdout.ToString(), stderr.ToString(), raw.ToArray());
    }

    /// <summary>A context like a run's, for tests that call a command's parts directly.</summary>
    public CliContext CreateContext(TextWriter stdout, TextWriter stderr, TextReader? input = null, TimeSpan? confirmationTimeout = null, Func<Stream>? openOutput = null) => new()
    {
        Out = stdout,
        OpenOutput = openOutput ?? (() => new MemoryStream()),
        Error = stderr,
        IsTerminal = Interactive,
        IsInteractive = Interactive,
        In = input ?? new StringReader(Input),
        WorkingDirectory = WorkingDirectory,
        ConfirmationTimeout = confirmationTimeout ?? ConfirmationTimeout,
        CreateHttpHandler = () => new RecordingHandler(WrapHandler is { } wrap ? wrap(_host.CreateHandler()) : _host.CreateHandler(), Requests),
        GetEnvironmentVariable = name => Variables.GetValueOrDefault(name),
        ProcessPath = ProcessPath,
        Delay = Delay,
        OpenBrowser = Browser,
    };

    /// <summary>Signs in with the local developer identity (and, when <paramref name="agent"/>, as the agent).</summary>
    public async Task LoginAsync(bool agent = false)
    {
        var saved = Agent;
        Agent = false;
        (await RunAsync(agent ? ["login", "--agent"] : ["login"])).Ok();
        Agent = saved;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Home, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary folder is harmless.
        }
    }
}

/// <summary>A module's operation exposed as its own MCP tool (docs/spec/08-agents.md#module-tools).</summary>
[Operation("sample.wordCount", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Count the words in a text (a module operation for the CLI and MCP tests).")]
[HttpEndpoint("POST", "sample/word-count")]
[McpTool("count_words", Description = "Count the words in a text.")]
[OperationExample("Count words", """{ "text": "Hello world" }""")]
[OperationReasons(UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WordCount : IOperation<WordCountResult>
{
    public required string Text { get; init; }
}

public sealed record WordCountResult(int Words);

internal sealed class WordCountHandler : IOperationHandler<WordCount, WordCountResult>
{
    public ValueTask<WordCountResult> Handle(WordCount op, OperationContext ctx, CancellationToken ct) =>
        ValueTask.FromResult(new WordCountResult(op.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
}

/// <summary>An operation only people and the site's own code may run: the stdio MCP server never offers it.</summary>
[Operation("sample.peopleOnly", Effect = Effect.Read, Scope = Scopes.ContentRead, NoAgents = true,
    Summary = "An operation only people may run (a module operation for the CLI and MCP tests).")]
[HttpEndpoint("GET", "sample/people-only")]
[McpTool("people_only", Description = "An operation only people may run.")]
[OperationExample("Run it", "{}")]
[OperationReasons(RefusedReason.AgentNotAllowed)]
public sealed record PeopleOnly : IOperation<WordCountResult>
{
    public string? Word { get; init; }
}

internal sealed class PeopleOnlyHandler : IOperationHandler<PeopleOnly, WordCountResult>
{
    public ValueTask<WordCountResult> Handle(PeopleOnly op, OperationContext ctx, CancellationToken ct) =>
        ValueTask.FromResult(new WordCountResult(op.Word?.Length ?? 0));
}

[OperationCatalog]
public static partial class SampleModuleOperations;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WordCount))]
[JsonSerializable(typeof(WordCountResult))]
[JsonSerializable(typeof(PeopleOnly))]
public sealed partial class SampleModuleJsonContext : JsonSerializerContext;

/// <summary>Records each request's method, path and whether it is a dry run before sending it on.</summary>
internal sealed class RecordingHandler(HttpMessageHandler inner, System.Collections.Concurrent.ConcurrentQueue<string> requests) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var dry = request.Headers.TryGetValues("Aronia-Dry-Run", out var values) && values.Contains("true") ? " (dry run)" : "";
        requests.Enqueue($"{request.Method} {request.RequestUri?.PathAndQuery}{dry}");
        return base.SendAsync(request, cancellationToken);
    }
}
