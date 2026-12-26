using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// A package's defaults must equal what a new C# instance of its type has (docs/spec/04-schema.md#content-types-from-packages):
/// nullable fields start null, enum defaults are the member whose value is 0, and [Default] agrees with the initializer.
/// </summary>
public sealed class PackageDefaultTests
{
    private const string RowOther = """
        [Entry("rowOther")]
        public sealed record RowOther : IEntry
        {
            [Title] public string Name { get; init; } = "";
        }
        """;

    private const string RowComponent = """
        [Component("rowComponent")]
        public sealed record RowComponent : IComponent
        {
            public string Text { get; init; } = "";
        }
        """;

    private const string RowMeta = """
        public sealed record RowMeta
        {
            public string Label { get; init; } = "";
        }
        """;

    private const string RowFile = """
        [Asset("rowFile")]
        public sealed record RowFile : IFile
        {
            [Invariant] public AssetBlob? Blob { get; init; }
            [Title] public string? Title { get; init; }
        }
        """;

    public static IEnumerable<object[]> Kinds()
    {
        static object[] Row(string kind, string definitions, string field, string compareKey = "rowThing") => [kind, definitions, field, compareKey];
        yield return Row("text empty", "", """public string Value { get; init; } = "";""");
        yield return Row("text default", "", """[Default("Hello")] public string Value { get; init; } = "Hello";""");
        yield return Row("int32 zero", "", "public int Value { get; init; } = 0;");
        yield return Row("int32 default", "", "[Default(7)] public int Value { get; init; } = 7;");
        yield return Row("int64 default", "", "[Default(7L)] public long Value { get; init; } = 7L;");
        yield return Row("float64 default", "", "[Default(2.5)] public double Value { get; init; } = 2.5;");
        yield return Row("decimal default", "", """[Default("1.5")] public decimal Value { get; init; } = 1.5m;""");
        yield return Row("boolean false", "", "public bool Value { get; init; } = false;");
        yield return Row("boolean default", "", "[Default(true)] public bool Value { get; init; } = true;");
        yield return Row("enum zero member without initializer", "public enum RowKind { Plain = 5, Friendly = 0 }", "public RowKind Value { get; init; }");
        yield return Row("enum zero member with default", "public enum RowKind { Plain = 5, Friendly = 0 }",
            "[Default(RowKind.Plain)] public RowKind Value { get; init; } = RowKind.Plain;");
        yield return Row("enum no zero member with default", "public enum RowKind { First = 1, Second = 2 }",
            "[Default(RowKind.Second)] public RowKind Value { get; init; } = RowKind.Second;");
        yield return Row("enum nullable", "public enum RowKind { First = 1, Second = 2 }", "public RowKind? Value { get; init; }");
        yield return Row("slug default", "", """[Default("hello-world")] public Slug Value { get; init; } = "hello-world";""");
        yield return Row("rich text empty", "", "public RichText Value { get; init; } = RichText.Empty;");
        yield return Row("list text empty", "", "public IReadOnlyList<string> Value { get; init; } = [];");
        yield return Row("list text default", "", """[Default("a", "b")] public IReadOnlyList<string> Value { get; init; } = ["a", "b"];""");
        yield return Row("list int default", "", "[Default(1, 2)] public IReadOnlyList<int> Value { get; init; } = [1, 2];");
        yield return Row("object new", RowMeta, "public RowMeta Value { get; init; } = new();");
        yield return Row("objects empty", RowMeta, "public IReadOnlyList<RowMeta> Value { get; init; } = [];");
        yield return Row("link nullable", "", "public Link? Value { get; init; }");
        yield return Row("ref nullable", RowOther, "public Ref<RowOther>? Value { get; init; }");
        yield return Row("refs empty", RowOther, "public Refs<RowOther> Value { get; init; } = [];");
        yield return Row("asset nullable", RowFile, "public Asset<RowFile>? Value { get; init; }");
        yield return Row("component nullable", RowComponent, "public Component<RowComponent>? Value { get; init; }");
        yield return Row("components empty", RowComponent, "public Components<RowComponent> Value { get; init; } = [];");
        yield return Row("date nullable", "", "public DateOnly? Value { get; init; }");
        yield return Row("time nullable", "", "public TimeOnly? Value { get; init; }");
        yield return Row("instant nullable", "", "public DateTimeOffset? Value { get; init; }");
        yield return Row("geo nullable", "", "public GeoPoint? Value { get; init; }");
        yield return Row("json nullable", "", "public System.Text.Json.JsonElement? Value { get; init; }");
        yield return Row("blob nullable", RowFile, "", "rowFile");
    }

    private sealed class RowContext(string packageName, byte[] packageImage) : AssemblyLoadContext(isCollectible: true)
    {
        private Assembly? _package;

        protected override Assembly? Load(AssemblyName assemblyName) =>
            assemblyName.Name == packageName ? _package : null;

        public Assembly LoadPackage() => _package ??= LoadFromStream(new MemoryStream(packageImage));

        public Assembly LoadSite(byte[] image) => LoadFromStream(new MemoryStream(image));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Whatever_a_package_build_accepts_the_site_records_what_a_new_instance_has(string kind, string definitions, string field, string compareKey)
    {
        var packageName = "Sample.Package." + Guid.NewGuid().ToString("N");
        var packageSource = $$"""
            using System;
            using System.Collections.Generic;
            using Aronia;
            [assembly: ContentPackage("row")]
            namespace Sample.Package;
            {{definitions}}
            [Entry("rowThing")]
            public sealed record RowThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                {{field}}
            }
            """;
        var packageRun = GeneratorHarness.RunGenerator(new ModelGenerator(), packageSource);
        Assert.True(packageRun.GeneratorDiagnostics.All(d => d.Severity != DiagnosticSeverity.Error),
            $"{kind}: the package build refused it: {string.Join("; ", packageRun.GeneratorDiagnostics.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");

        var compiled = GeneratorHarness.CompileAssemblyImage(packageName, packageSource);
        var siteRun = GeneratorHarness.RunGenerator(new ModelGenerator(), [compiled.Reference], """
            using Aronia;
            using Sample.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(RowThing))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);
        Assert.DoesNotContain(siteRun.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(siteRun.CompileErrors);

        using var stream = new MemoryStream();
        var emitted = siteRun.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        var context = new RowContext(packageName, compiled.Image);
        try
        {
            var packageAssembly = context.LoadPackage();
            var siteAssembly = context.LoadSite(stream.ToArray());
            var modelType = siteAssembly.GetType("Sample.Model.PackageModel")!;
            var model = (Aronia.ContentModel)modelType.GetProperty("Model")!.GetValue(null)!;
            var info = model.Types.Single(t => t.Key == compareKey);
            var typeName = compareKey == "rowFile" ? "RowFile" : "RowThing";
            var packageType = packageAssembly.GetType("Sample.Package." + typeName)!;
            var instance = Activator.CreateInstance(packageType)!;
            var fresh = info.ToFields(instance);
            var recorded = info.ToFields(info.FromFields(new JsonObject()));
            Assert.True(JsonNode.DeepEquals(fresh, recorded), $"{kind}: a new instance has {fresh.ToJsonString()}, and the site records {recorded.ToJsonString()}");
        }
        finally
        {
            context.Unload();
        }
    }

    [Theory]
    [InlineData("public string? Value { get; init; } = \"\";")]
    [InlineData("public int? Value { get; init; } = 0;")]
    [InlineData("public bool? Value { get; init; } = false;")]
    [InlineData("public RowMeta? Value { get; init; } = new();")]
    public void A_nullable_package_field_cannot_have_a_non_null_initializer(string field)
    {
        var source = $$"""
            using Aronia;
            [assembly: ContentPackage("nullable")]
            namespace Sample.Package;
            {{RowMeta}}
            [Entry("nullableThing")]
            public sealed record NullableThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                {{field}}
            }
            """;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        var message = error.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(message.Contains("nullable field's initializer must be null", StringComparison.Ordinal), message);
    }

    [Theory]
    [InlineData("public string? Value { get; init; }")]
    [InlineData("public string? Value { get; init; } = null;")]
    [InlineData("public int? Value { get; init; } = null;")]
    [InlineData("public RowMeta? Value { get; init; } = null;")]
    public void A_nullable_package_field_that_is_null_builds(string field)
    {
        var source = $$"""
            using Aronia;
            [assembly: ContentPackage("nullable")]
            namespace Sample.Package;
            {{RowMeta}}
            [Entry("nullableThing")]
            public sealed record NullableThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                {{field}}
            }
            """;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
        Assert.Empty(run.GeneratorDiagnostics);
    }

    [Fact]
    public void A_package_refuses_an_enum_initializer_that_isnt_the_member_with_value_zero()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            [assembly: ContentPackage("tone")]
            namespace Sample.Package;
            public enum Tone { Plain = 5, Friendly = 0 }
            [Entry("toneThing")]
            public sealed record ToneThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public Tone Value { get; init; } = Tone.Plain;
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        Assert.Contains("enum member with value 0", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_refuses_an_enum_without_a_zero_member_unless_required_nullable_or_default()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            [assembly: ContentPackage("tone")]
            namespace Sample.Package;
            public enum Tone { First = 1, Second = 2 }
            [Entry("toneThing")]
            public sealed record ToneThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public Tone Value { get; init; }
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        Assert.Contains("no member with value 0", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var allowed = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            [assembly: ContentPackage("tone")]
            namespace Sample.Package;
            public enum Tone { First = 1, Second = 2 }
            [Entry("toneThing")]
            public sealed record ToneThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public required Tone Required { get; init; }
                public Tone? Nullable { get; init; }
                [Default(Tone.Second)] public Tone Defaulted { get; init; } = Tone.Second;
            }
            """);
        Assert.Empty(allowed.GeneratorDiagnostics);
    }

    [Fact]
    public void A_package_refuses_a_default_that_doesnt_match_the_initializer()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            [assembly: ContentPackage("mismatch")]
            namespace Sample.Package;
            [Entry("mismatchThing")]
            public sealed record MismatchThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                [Default(true)] public bool Value { get; init; } = false;
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        Assert.Contains("doesn't match [Default", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Default(0)]")]
    [InlineData("[Default(Other.A)]")]
    public void A_default_on_an_enum_field_must_be_a_member_of_the_fields_own_enum(string attribute)
    {
        var source = $$"""
            using Aronia;
            namespace Sample.Model;
            [ContentModel]
            public sealed partial class SampleModel : IContentModel;
            public enum Other { A = 0 }
            public enum Tone { First = 0 }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                {{attribute}} public Tone Value { get; init; } = Tone.First;
            }
            """;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("an enum field wants a member of Tone", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }
}
