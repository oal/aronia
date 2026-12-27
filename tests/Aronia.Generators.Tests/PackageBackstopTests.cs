using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// The backstop over a package with many shapes (docs/spec/04-schema.md#content-types-from-packages): every content
/// type and plain object's new instance is serialized and compared with the site manifest's defaults. The same helper
/// is in Aronia.Testing, for a package such as Aronia.Forms to run over itself later.
/// </summary>
public sealed class PackageBackstopTests
{
    private const string Package = """
        using System.Collections.Generic;
        using Aronia;
        [assembly: ContentPackage("form")]

        namespace Sample.Package;

        public enum FormTone
        {
            Plain = 0,
            Friendly = 1,
        }

        public sealed record FormDetail
        {
            [Default("x")]
            public string Text { get; init; } = "x";

            [Default(1, 2)]
            public IReadOnlyList<int> Counts { get; init; } = [1, 2];
        }

        public sealed record FormMeta
        {
            [Default(true)]
            public bool Public { get; init; } = true;

            public string? Source { get; init; }

            public FormDetail Detail { get; init; } = new();
        }

        public interface IFormInput : IComponent;

        public interface IFormHolder
        {
            public sealed record Nested
            {
                [Default(true)]
                public bool On { get; init; } = true;

                public string? Text { get; init; }
            }

            [Component("formNestedInput")]
            public sealed record NestedInput : IComponent
            {
                public string Text { get; init; } = "";
            }
        }

        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title]
            public string Name { get; init; } = "";

            public bool Enabled { get; init; } = false;

            [Default(true)]
            public bool Anonymous { get; init; } = true;

            [Default(3)]
            public int Rounds { get; init; } = 3;

            [Default(7L)]
            public long Total { get; init; } = 7L;

            [Default(2.5)]
            public double Score { get; init; } = 2.5;

            [Default("1.5")]
            public decimal Price { get; init; } = 1.5m;

            [Default("Say it plainly")]
            public string Hint { get; init; } = "Say it plainly";

            public string Empty { get; init; } = string.Empty;

            public Slug Handle { get; init; }

            public RichText Body { get; init; } = RichText.Empty;

            [Default(FormTone.Friendly)]
            public FormTone Tone { get; init; } = FormTone.Friendly;

            [Default("one", "two")]
            public IReadOnlyList<string> Tags { get; init; } = ["one", "two"];

            [Default(1, 2)]
            public IReadOnlyList<int> Numbers { get; init; } = [1, 2];

            public FormMeta Meta { get; init; } = new();

            public FormDetail Detail { get; init; } = new();

            public IReadOnlyList<FormMeta> Metas { get; init; } = [];

            public FormMeta? MaybeMeta { get; init; }

            public string? Note { get; init; }

            public int? Count { get; init; } = default(int?);

            public IFormHolder.Nested Nested { get; init; } = new();

            public Components<IFormInput> Inputs { get; init; } = [];

            public Component<FormText>? Input { get; init; }
        }

        [Component("formText")]
        public sealed record FormText : IFormInput
        {
            public required string Prompt { get; init; }

            public bool Required { get; init; } = false;
        }
        """;

    private const string Site = """
        using Aronia;
        using Sample.Package;
        namespace Sample.Model;
        [ContentModel(Include = typeof(FormEntry))]
        public sealed partial class PackageModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """;

    private sealed class LoadContext(string packageName, byte[] packageImage) : AssemblyLoadContext(isCollectible: true)
    {
        private Assembly? _package;

        protected override Assembly? Load(AssemblyName assemblyName) =>
            assemblyName.Name == packageName ? _package : null;

        public Assembly LoadPackage() => _package ??= LoadFromStream(new MemoryStream(packageImage));

        public Assembly LoadSite(byte[] image) => LoadFromStream(new MemoryStream(image));
    }

    [Fact]
    public void Every_type_and_plain_object_of_a_package_matches_the_manifests_defaults()
    {
        var packageName = "Acme.Forms";
        var packageBuild = GeneratorHarness.RunGeneratorInAssembly(packageName, new ModelGenerator(), Package);
        Assert.Empty(packageBuild.GeneratorDiagnostics);
        Assert.Empty(packageBuild.CompileErrors);

        var compiled = GeneratorHarness.CompileAssemblyImage(packageName, Package);
        foreach (var (kind, reference) in compiled.AllReferences())
        {
            var siteRun = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], Site);
            Assert.DoesNotContain(siteRun.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(siteRun.CompileErrors);

            using var stream = new MemoryStream();
            var emitted = siteRun.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
            var context = new LoadContext(packageName, compiled.Image);
            try
            {
                var packageAssembly = context.LoadPackage();
                var siteAssembly = context.LoadSite(stream.ToArray());
                var modelType = siteAssembly.GetType("Sample.Model.PackageModel")!;
                var model = (Aronia.ContentModel)modelType.GetProperty("Model")!.GetValue(null)!;
                var differences = Aronia.Testing.ContentPackageDefaults.Compare(packageAssembly, model, modelType);
                Assert.True(differences.Count == 0, $"{kind}: {string.Join("; ", differences)}");
            }
            finally
            {
                context.Unload();
            }
        }
    }
}
