using System.Collections.Immutable;
using System.Net;
using Aronia.Cli.Output;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.CSharp;
using Aronia.Generators;

namespace Aronia.Cli.Tests;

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

/// <summary>
/// Snapshot assertions against files in Snapshots/. A mismatch writes a <c>.received</c> file next to the
/// snapshot. Set <c>ARONIA_UPDATE_SNAPSHOTS=1</c> to accept new output.
/// </summary>
internal static class Snapshot
{
    public static void Match(string name, string actual)
    {
        var directory = Repo.PathOf("tests", "Aronia.Cli.Tests", "Snapshots");
        var verified = Path.Combine(directory, name + ".verified.txt");
        var received = Path.Combine(directory, name + ".received.txt");
        actual = actual.Replace("\r\n", "\n", StringComparison.Ordinal);
        var update = Environment.GetEnvironmentVariable("ARONIA_UPDATE_SNAPSHOTS") == "1";

        if (update || !File.Exists(verified))
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(verified, actual);
            File.Delete(received);
            Assert.True(update, $"A new snapshot was written to {verified}. Review it and run the tests again.");
            return;
        }

        var expected = File.ReadAllText(verified).Replace("\r\n", "\n", StringComparison.Ordinal);
        if (expected == actual)
        {
            File.Delete(received);
            return;
        }
        File.WriteAllText(received, actual);
        Assert.Fail($"Generated output differs from {verified}. See {received}; set ARONIA_UPDATE_SNAPSHOTS=1 to accept it.");
    }
}

/// <summary>Runs the model source generator over C# source and returns the manifest it emits.</summary>
internal static class ModelCompiler
{
    private static readonly ImmutableArray<MetadataReference> References = LoadReferences();

    public static string Manifest(params string[] sources) => Manifest([], sources);

    /// <summary>The manifest of a model with additional files (its <c>Labels.{language}.resx</c>), each a path and its text.</summary>
    public static string Manifest(IReadOnlyList<(string Path, string Text)> additionalFiles, params string[] sources)
    {
        var (manifest, diagnostics) = Compile(additionalFiles, requireManifest: true, sources);
        Assert.Empty(diagnostics);
        return manifest;
    }

    /// <summary>The generator diagnostics of a model that is expected to be refused.</summary>
    public static IReadOnlyList<string> DiagnosticIds(params string[] sources)
    {
        var (_, diagnostics) = Compile([], requireManifest: false, sources);
        return diagnostics;
    }

    private static (string Manifest, IReadOnlyList<string> Diagnostics) Compile(IReadOnlyList<(string Path, string Text)> additionalFiles, params string[] sources)
    {
        return Compile(additionalFiles, requireManifest: true, sources);
    }

    private static (string Manifest, IReadOnlyList<string> Diagnostics) Compile(IReadOnlyList<(string Path, string Text)> additionalFiles, bool requireManifest, params string[] sources)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Sample.Model",
            [.. sources.Select(source => CSharpSyntaxTree.ParseText(source, parse))],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new ModelGenerator().AsSourceGenerator()],
            additionalTexts: [.. additionalFiles.Select(f => (AdditionalText)new InMemoryText(f.Path, f.Text))], parseOptions: parse, optionsProvider: new LabelOptions());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var result = driver.GetRunResult();
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = result.Results.SelectMany(r => r.GeneratedSources).Where(s => s.HintName == "aronia.schema.g.cs").Select(s => s.SourceText.ToString()).FirstOrDefault();
        if (requireManifest && generated is null)
        {
            throw new InvalidOperationException("The generator emitted no manifest.");
        }
        return (generated is null ? "" : ExtractManifest(generated), [.. result.Diagnostics.Select(d => d.Id)]);
    }

    /// <summary>Names the package a label file belongs to, as the build does: the folder of its project, unless it is the model's own.</summary>
    private sealed class LabelOptions : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(null);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) =>
            new Options(Path.GetFileName(Path.GetDirectoryName(textFile.Path)) is "Aronia.Forms" ? "Aronia.Forms" : null);

        private sealed class Options(string? package) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
            {
                value = key == "build_metadata.AdditionalFiles.AroniaPackageAssembly" ? package : null;
                return value is not null;
            }
        }
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText
    {
        public override string Path => path;

        public override Microsoft.CodeAnalysis.Text.SourceText GetText(CancellationToken cancellationToken = default) =>
            Microsoft.CodeAnalysis.Text.SourceText.From(text);
    }

    /// <summary>The manifest constant, read the way the build target reads it into aronia.schema.json.</summary>
    private static string ExtractManifest(string generated)
    {
        var lines = generated.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimEnd().EndsWith("ManifestJson = \"\"\"\"", StringComparison.Ordinal)) + 1;
        var stop = Array.FindIndex(lines, start, l => l.Trim() == "\"\"\"\";");
        Assert.True(start > 0 && stop > start, "The generated source has no manifest constant.");
        return string.Join("\n", lines[start..stop]) + "\n";
    }

    private static ImmutableArray<MetadataReference> LoadReferences()
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "mscorlib.dll" or "netstandard.dll")
            .ToList();
        paths.Add(typeof(Aronia.RichText).Assembly.Location);
        // The sample's model has the forms package's types.
        paths.Add(typeof(Aronia.Forms.FormEntry).Assembly.Location);
        return [.. paths.Distinct().Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
    }
}

/// <summary>Runs the CLI in process against a temporary working directory.</summary>
internal sealed class CliHarness : IDisposable
{
    public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("aronia-cli-").FullName;

    public Func<HttpRequestMessage, HttpResponseMessage> Http { get; set; } =
        _ => throw new HttpRequestException("Connection refused");

    public sealed record Result(int ExitCode, string Out, string Error, byte[]? RawOutput = null)
    {
        public byte[] Raw => RawOutput ?? [];

        public System.Text.Json.Nodes.JsonObject Json => (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(Out)!;

        public Result Ok()
        {
            Assert.True(ExitCode == 0, $"exit {ExitCode}\nstdout: {Out}\nstderr: {Error}");
            return this;
        }
    }

    public string Write(string relativePath, string content)
    {
        var path = Path.Combine(Directory, relativePath);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string Read(string relativePath) => File.ReadAllText(Path.Combine(Directory, relativePath));

    public bool Exists(string relativePath) => File.Exists(Path.Combine(Directory, relativePath));

    /// <summary>The executable the CLI sees itself run as: a native binary on the PATH (it prints <c>aronia …</c>) unless a test says otherwise.</summary>
    public string? ProcessPath { get; set; } = "/usr/local/bin/aronia";

    /// <summary>Environment variables the CLI sees, before the machine's own.</summary>
    public Dictionary<string, string?> EnvironmentVariables { get; } = new(StringComparer.Ordinal);

    /// <summary>How long a file download may go without a byte.</summary>
    public TimeSpan DownloadIdleTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Scripted keys for interactive prompts. Null makes prompts use their numbered-list fallback.</summary>
    public Func<CancellationToken, Task<KeyStroke?>>? ReadKey { get; set; }

    /// <summary>The terminal width prompts see (default 80).</summary>
    public Func<int>? TerminalWidth { get; set; }

    /// <summary>Puts the terminal in key mode. Default: a no-op, as a terminal that supports keys.</summary>
    public Func<IDisposable?>? EnterKeyMode { get; set; }

    /// <summary>Runs the commands <c>aronia new</c> starts (dotnet --version, new install, new aronia, tool restore). Default: success with no output.</summary>
    public Func<ProcessCommand, CancellationToken, Task<ProcessResult>>? RunProcess { get; set; }

    /// <summary>Runs the long-running child <c>aronia new</c> hands the terminal to (dotnet aronia dev). Default: exit 0.</summary>
    public Func<ProcessCommand, CancellationToken, Task<int>>? RunInheritedProcess { get; set; }

    public CliContext Context(TextWriter output, TextWriter error, bool terminal = false, TimeSpan? devHostNotOursWait = null, TextReader? input = null, Func<Stream>? openOutput = null) => new()
    {
        Out = output,
        OpenOutput = openOutput ?? (() => new MemoryStream()),
        Error = error,
        IsTerminal = terminal,
        In = input ?? TextReader.Null,
        IsInteractive = input is not null,
        ReadKey = ReadKey,
        EnterKeyMode = EnterKeyMode ?? (() => NoopDisposable.Instance),
        TerminalWidth = TerminalWidth ?? (() => 80),
        RunProcess = RunProcess ?? ((_, _) => Task.FromResult(new ProcessResult(0, "", ""))),
        RunInheritedProcess = RunInheritedProcess ?? ((_, _) => Task.FromResult(0)),
        WorkingDirectory = Directory,
        ProcessPath = ProcessPath,
        CreateHttpHandler = () => new StubHandler(Http),
        WatchDebounce = TimeSpan.FromMilliseconds(50),
        DownloadIdleTimeout = DownloadIdleTimeout,
        DevHostNotOursWait = devHostNotOursWait ?? TimeSpan.FromSeconds(10),
        GetEnvironmentVariable = name => EnvironmentVariables.TryGetValue(name, out var value)
            ? value
            : name switch
            {
                "ARONIA_DEV_LOCK_DIR" => System.IO.Path.Combine(Directory, ".aronia-dev-locks"),
                // A person types at the terminal, whoever runs the tests.
                "ARONIA_AGENT" when input is not null => "0",
                _ => Environment.GetEnvironmentVariable(name),
            },
    };

    public async Task<Result> RunAsync(params string[] args) => await RunAsync(terminal: false, args);

    public async Task<Result> RunAsync(CancellationToken cancellationToken, params string[] args) => await RunAsync(terminal: false, cancellationToken, args);

    public async Task<Result> RunAsync(bool terminal, params string[] args) => await RunAsync(terminal, TestContext.Current.CancellationToken, args);

    private async Task<Result> RunAsync(bool terminal, CancellationToken cancellationToken, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var raw = new MemoryStream();
        var exit = await AroniaCli.RunAsync(args, Context(output, error, terminal, openOutput: () => raw), cancellationToken);
        return new Result(exit, output.ToString(), error.ToString(), raw.ToArray());
    }

    /// <summary>Runs the CLI with interactive streams; <paramref name="input"/> answers prompts that use the typed-line fallback.</summary>
    public async Task<Result> RunInteractiveAsync(TextReader input, params string[] args) =>
        await RunInteractiveAsync(TestContext.Current.CancellationToken, input, args);

    public async Task<Result> RunInteractiveAsync(CancellationToken cancellationToken, TextReader input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await AroniaCli.RunAsync(args, Context(output, error, terminal: true, input: input), cancellationToken);
        return new Result(exit, output.ToString(), error.ToString());
    }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType) };
}
