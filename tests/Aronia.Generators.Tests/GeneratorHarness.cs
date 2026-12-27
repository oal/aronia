using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.Generators.Tests;

/// <summary>Runs a generator over source text against the real Aronia assemblies.</summary>
internal static class GeneratorHarness
{
    internal static readonly ImmutableArray<MetadataReference> References = LoadReferences();

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    public sealed record Run(GeneratorDriverRunResult Result, Compilation Output)
    {
        /// <summary>The warnings and errors the generator reports: what fails or clutters a build.</summary>
        public IReadOnlyList<Diagnostic> GeneratorDiagnostics => [.. Result.Diagnostics.Where(d => d.Severity > DiagnosticSeverity.Info)];

        /// <summary>Every diagnostic the generator reports, its suggestions (Info, such as ARN0037) included.</summary>
        public IReadOnlyList<Diagnostic> AllDiagnostics => Result.Diagnostics;

        public IReadOnlyList<Diagnostic> CompileErrors =>
            [.. Output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];

        public string Source(string hintName) =>
            Result.Results.SelectMany(r => r.GeneratedSources).Single(s => s.HintName == hintName).SourceText.ToString();

        public IReadOnlyList<string> HintNames => [.. Result.Results.SelectMany(r => r.GeneratedSources).Select(s => s.HintName).Order(StringComparer.Ordinal)];
    }

    public static Run RunGenerator(IIncrementalGenerator generator, params string[] sources) =>
        RunGeneratorCore("Sample.Model", generator, Array.Empty<(string Path, string Text, string? Package)>(), Array.Empty<MetadataReference>(), allowCompileErrors: false, sources);

    /// <summary>Runs the generator over source text compiled as an assembly of the given name (such as a package or its site).</summary>
    public static Run RunGeneratorInAssembly(string assemblyName, IIncrementalGenerator generator, params string[] sources) =>
        RunGeneratorCore(assemblyName, generator, Array.Empty<(string Path, string Text, string? Package)>(), Array.Empty<MetadataReference>(), allowCompileErrors: false, sources);

    /// <summary>Runs the generator for an assembly with additional files (a package's <c>Labels.{language}.resx</c>).</summary>
    public static Run RunGeneratorInAssembly(string assemblyName, IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text)> additionalFiles, params string[] sources) =>
        RunGeneratorCore(assemblyName, generator, WithoutPackages(additionalFiles), Array.Empty<MetadataReference>(), allowCompileErrors: false, sources);

    /// <summary>Runs the generator for an assembly with additional files and their package assembly metadata.</summary>
    public static Run RunGeneratorInAssembly(string assemblyName, IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text, string? Package)> additionalFiles, params string[] sources) =>
        RunGeneratorCore(assemblyName, generator, additionalFiles, Array.Empty<MetadataReference>(), allowCompileErrors: false, sources);

    /// <summary>Runs the generator for an assembly with additional files and visible MSBuild properties (such as <c>AroniaContentPackage</c>).</summary>
    public static Run RunGeneratorInAssemblyWithProperties(string assemblyName, IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text)> additionalFiles,
        IReadOnlyDictionary<string, string> globalOptions, params string[] sources) =>
        RunGeneratorCoreWithOptions(assemblyName, generator, WithoutPackages(additionalFiles), Array.Empty<MetadataReference>(), allowCompileErrors: false, globalOptions, sources);

    /// <summary>Runs the generator for a test that expects the model's C# itself not to compile (an error the C# compiler leaves).</summary>
    public static Run RunGeneratorAllowingCompileErrors(IIncrementalGenerator generator, params string[] sources) =>
        RunGenerator(generator, Array.Empty<(string Path, string Text)>(), Array.Empty<MetadataReference>(), allowCompileErrors: true, sources);

    /// <summary>Runs the generator with additional metadata references, allowing compile errors (a refused package read from raw metadata).</summary>
    public static Run RunGeneratorAllowingCompileErrors(IIncrementalGenerator generator, IReadOnlyList<MetadataReference> extraReferences, params string[] sources) =>
        RunGeneratorCore("Sample.Model", generator, Array.Empty<(string Path, string Text, string? Package)>(), extraReferences, allowCompileErrors: true, sources);

    /// <summary>Runs the generator with additional files (a model's <c>Labels.{language}.resx</c>), each a path and its text.</summary>
    public static Run RunGenerator(IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text)> additionalFiles, params string[] sources) =>
        RunGenerator(generator, additionalFiles, Array.Empty<MetadataReference>(), allowCompileErrors: false, sources);

    /// <summary>Runs the generator with additional files and their package assembly metadata.</summary>
    public static Run RunGenerator(IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text, string? Package)> additionalFiles, params string[] sources) =>
        RunGeneratorCore("Sample.Model", generator, additionalFiles, Array.Empty<MetadataReference>(), allowCompileErrors: false, sources);

    /// <summary>Runs the generator with additional metadata references (a compiled package assembly).</summary>
    public static Run RunGenerator(IIncrementalGenerator generator, IReadOnlyList<MetadataReference> extraReferences, params string[] sources) =>
        RunGenerator(generator, Array.Empty<(string Path, string Text)>(), extraReferences, allowCompileErrors: false, sources);

    /// <summary>Runs the generator with additional files and metadata references.</summary>
    public static Run RunGenerator(IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text)> additionalFiles,
        IReadOnlyList<MetadataReference> extraReferences, params string[] sources) =>
        RunGenerator(generator, additionalFiles, extraReferences, allowCompileErrors: false, sources);

    /// <summary>Runs the generator with additional files, their package assembly metadata and metadata references.</summary>
    public static Run RunGenerator(IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text, string? Package)> additionalFiles,
        IReadOnlyList<MetadataReference> extraReferences, params string[] sources) =>
        RunGeneratorCore("Sample.Model", generator, additionalFiles, extraReferences, allowCompileErrors: false, sources);

    private static Run RunGenerator(IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text)> additionalFiles,
        IReadOnlyList<MetadataReference> extraReferences, bool allowCompileErrors, params string[] sources) =>
        RunGeneratorCore("Sample.Model", generator, WithoutPackages(additionalFiles), extraReferences, allowCompileErrors, sources);

    private static IReadOnlyList<(string Path, string Text, string? Package)> WithoutPackages(IReadOnlyList<(string Path, string Text)> files) =>
        [.. files.Select(f => (f.Path, f.Text, (string?)null))];

    private static Run RunGeneratorCore(string assemblyName, IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text, string? Package)> additionalFiles,
        IReadOnlyList<MetadataReference> extraReferences, bool allowCompileErrors, params string[] sources) =>
        RunGeneratorCoreWithOptions(assemblyName, generator, additionalFiles, extraReferences, allowCompileErrors, null, sources);

    private static Run RunGeneratorCoreWithOptions(string assemblyName, IIncrementalGenerator generator, IReadOnlyList<(string Path, string Text, string? Package)> additionalFiles,
        IReadOnlyList<MetadataReference> extraReferences, bool allowCompileErrors, IReadOnlyDictionary<string, string>? globalOptions, string[] sources)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, ParseOptions, path: $"Source{i}.cs")),
            [.. References, .. extraReferences],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()],
            additionalTexts: [.. additionalFiles.Select(f => (AdditionalText)new InMemoryText(f.Path, f.Text))], parseOptions: ParseOptions,
            optionsProvider: new InMemoryOptionsProvider(additionalFiles, globalOptions));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var run = new Run(driver.GetRunResult(), output);
        if (!allowCompileErrors)
        {
            Assert.Empty(run.CompileErrors);
        }
        return run;
    }

    /// <summary>A compiled assembly's bytes and the metadata reference a model uses to name it.</summary>
    public sealed record CompiledAssembly(MetadataReference Reference, byte[] Image, CSharpCompilation Compilation)
    {
        /// <summary>An IDE-style compilation reference, whose package symbols still carry their source syntax.</summary>
        public MetadataReference CompilationReference => Compilation.ToMetadataReference();

        /// <summary>A separate reference assembly emitted with metadata only, as a reference output is.</summary>
        public MetadataReference ReferenceAssemblyReference { get; init; } = null!;

        /// <summary>The three references a site's model can use for the package: the emitted assembly, a reference assembly and ToMetadataReference().</summary>
        public (string Kind, MetadataReference Reference)[] AllReferences()
        {
            var toMetadata = Compilation.ToMetadataReference();
            return
            [
                ("emitted", Reference),
                ("reference", ReferenceAssemblyReference),
                ("ToMetadataReference", toMetadata),
            ];
        }
    }

    /// <summary>Compiles an assembly to reference from a model (such as a content package built separately).</summary>
    public static MetadataReference CompileAssembly(string name, params string[] sources) =>
        CompileAssemblyImage(name, sources).Reference;

    /// <summary>Compiles an assembly with additional references (a package that uses another package's types).</summary>
    public static MetadataReference CompileAssembly(string name, IReadOnlyList<MetadataReference> extraReferences, params string[] sources) =>
        CompileAssemblyImage(name, extraReferences, sources).Reference;

    public static CompiledAssembly CompileAssemblyImage(string name, params string[] sources) =>
        CompileAssemblyImage(name, Array.Empty<MetadataReference>(), sources);

    public static CompiledAssembly CompileAssemblyImage(string name, IReadOnlyList<MetadataReference> extraReferences, params string[] sources)
    {
        var compilation = CSharpCompilation.Create(
            name,
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, ParseOptions, path: $"{name}{i}.cs")),
            [.. References, .. extraReferences],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var image = stream.ToArray();
        using var referenceStream = new MemoryStream();
        var referenceEmit = compilation.Emit(referenceStream, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(metadataOnly: true),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(referenceEmit.Success, string.Join("\n", referenceEmit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return new CompiledAssembly(MetadataReference.CreateFromImage(image), image, compilation)
        {
            ReferenceAssemblyReference = MetadataReference.CreateFromImage(referenceStream.ToArray()),
        };
    }

    private sealed class InMemoryOptionsProvider : AnalyzerConfigOptionsProvider
    {
        private readonly Dictionary<string, string?> _packages;
        private readonly InMemoryOptions _global;
        private static readonly InMemoryOptions None = new(new Dictionary<string, string>());

        public InMemoryOptionsProvider(IReadOnlyList<(string Path, string Text, string? Package)> files, IReadOnlyDictionary<string, string>? globalOptions)
        {
            _packages = files.GroupBy(f => f.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Package, StringComparer.Ordinal);
            _global = globalOptions is null ? None : new InMemoryOptions(globalOptions);
        }

        public override AnalyzerConfigOptions GlobalOptions => _global;

        public override AnalyzerConfigOptions GetOptions(Microsoft.CodeAnalysis.SyntaxTree tree) => None;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) =>
            _packages.TryGetValue(textFile.Path, out var package) && package is not null
                ? new InMemoryOptions(new Dictionary<string, string> { [LabelFiles.PackageAssemblyOption] = package })
                : None;
    }

    private sealed class InMemoryOptions(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) =>
            values.TryGetValue(key, out value!);
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText
    {
        public override string Path => path;

        public override Microsoft.CodeAnalysis.Text.SourceText GetText(CancellationToken cancellationToken = default) =>
            Microsoft.CodeAnalysis.Text.SourceText.From(text);
    }

    private static ImmutableArray<MetadataReference> LoadReferences()
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "mscorlib.dll" or "netstandard.dll")
            .ToList();
        paths.Add(typeof(RichText).Assembly.Location);
        paths.Add(typeof(Aronia.Operations.OperationDescriptor).Assembly.Location);
        paths.Add(typeof(IServiceCollection).Assembly.Location);
        return [.. paths.Distinct().Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
    }
}

/// <summary>
/// Snapshot assertions against files in Snapshots/. A mismatch writes a <c>.received</c> file next to the
/// snapshot. Set <c>ARONIA_UPDATE_SNAPSHOTS=1</c> to accept new output.
/// </summary>
internal static class Snapshot
{
    // Found from the test binary, not [CallerFilePath]: deterministic CI builds map source paths to /_/.
    private static readonly string Directory_ = Path.Combine(RepositoryRoot(), "tests", "Aronia.Generators.Tests", "Snapshots");

    public static void Match(string name, string actual)
    {
        var directory = Directory_;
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

    private static string RepositoryRoot()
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
