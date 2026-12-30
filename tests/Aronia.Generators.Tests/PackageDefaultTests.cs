using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// A package's stored fields must start with the value the site records from metadata: the package's own build accepts a
/// short list of initializer and constructor forms, refuses everything else, and checks its public base records whether
/// or not a type in the package derives from them (docs/spec/04-schema.md#content-types-from-packages).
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
        public record RowMeta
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

    private const string Header = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        [assembly: ContentPackage("row")]
        namespace Sample.Package;
        """;

    private static string PackageSource(string definitions, string baseType, string members, string declaration = "") => $$"""
        {{Header}}
        {{definitions}}
        [Entry("rowThing")]
        public record RowThing{{declaration}} : {{baseType}}
        {
            [Title] public string Name { get; init; } = "";
            {{members}}
        }
        """;

    private static string RawSource(string body) => Header + "\n" + body;

    private static string SiteFor(string typeName) => $$"""
        using Aronia;
        using Sample.Package;
        namespace Sample.Model;
        [ContentModel(Include = typeof({{typeName}}))]
        public sealed partial class PackageModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """;

    private static string CheckKeyFor(string compareKey) => compareKey == "rowFile" ? "RowFile" : "RowThing";

    private static JsonObject ManifestJson(GeneratorHarness.Run run)
    {
        var source = run.Source("aronia.schema.g.cs");
        var start = source.IndexOf("\"\"\"\"", StringComparison.Ordinal);
        var end = source.IndexOf("\"\"\"\"", start + 4, StringComparison.Ordinal);
        return JsonNode.Parse(source[(start + 4)..end])!.AsObject();
    }

    public static IEnumerable<object[]> AcceptedForms()
    {
        static object[] Row(string label, string definitions, string members, string fieldKey = "value", string baseType = "IEntry", string compareKey = "rowThing", string declaration = "") =>
            [label, definitions, baseType, members, fieldKey, compareKey, declaration];

        // Every field kind has an accepted row here.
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
        yield return Row("enum zero member constant", "public enum RowKind { Plain = 5, Friendly = 0 }",
            "public RowKind Value { get; init; } = RowKind.Friendly;");
        yield return Row("enum zero member with default", "public enum RowKind { Plain = 5, Friendly = 0 }",
            "[Default(RowKind.Plain)] public RowKind Value { get; init; } = RowKind.Plain;");
        yield return Row("enum no zero member with default", "public enum RowKind { First = 1, Second = 2 }",
            "[Default(RowKind.Second)] public RowKind Value { get; init; } = RowKind.Second;");
        yield return Row("enum nullable", "public enum RowKind { First = 1, Second = 2 }", "public RowKind? Value { get; init; }");
        yield return Row("slug default", "", """[Default("hello-world")] public Slug Value { get; init; } = "hello-world";""");
        yield return Row("rich text nullable", "", "public RichText? Value { get; init; }");
        yield return Row("rich text component nullable", RowComponent, "public RichText<RowComponent>? Value { get; init; }");
        yield return Row("list text empty", "", "public IReadOnlyList<string> Value { get; init; } = [];");
        yield return Row("list text default", "", """[Default("a", "b")] public IReadOnlyList<string> Value { get; init; } = ["a", "b"];""");
        yield return Row("list int default", "", "[Default(1, 2)] public IReadOnlyList<int> Value { get; init; } = [1, 2];");
        yield return Row("list enum default", "public enum RowKind { First = 1, Second = 2 }",
            "[Default(RowKind.First, RowKind.Second)] public IReadOnlyList<RowKind> Value { get; init; } = [RowKind.First, RowKind.Second];");
        yield return Row("list double default", "", "[Default(1.5)] public IReadOnlyList<double> Value { get; init; } = [1.5];");
        yield return Row("list decimal default", "", """[Default("1.5")] public IReadOnlyList<decimal> Value { get; init; } = [1.5m];""");
        yield return Row("list slug default", "", """[Default("hello-world")] public IReadOnlyList<Slug> Value { get; init; } = ["hello-world"];""");
        yield return Row("list bool default", "", "[Default(true)] public IReadOnlyList<bool> Value { get; init; } = [true];");
        yield return Row("list long default", "", "[Default(7L)] public IReadOnlyList<long> Value { get; init; } = [7L];");
        yield return Row("object new", RowMeta, "public RowMeta Value { get; init; } = new();");
        yield return Row("object new named", RowMeta, "public RowMeta Value { get; init; } = new RowMeta();");
        yield return Row("object nullable", RowMeta, "public RowMeta? Value { get; init; }");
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
        yield return Row("blob nullable", RowFile, "", "blob", compareKey: "rowFile");

        // Initializer and constructor forms.
        yield return Row("constant folded", "", "[Default(3)] public int Value { get; init; } = 1 + 2;");
        yield return Row("string empty property", "", "public string Value { get; init; } = string.Empty;");
        yield return Row("rich text empty property", "", "public RichText Value { get; init; } = RichText.Empty;");
        yield return Row("rich text component empty property", RowComponent,
            "public RichText<RowComponent> Value { get; init; } = RichText<RowComponent>.Empty;");
        yield return Row("slug without initializer", "", "public Slug Value { get; init; }");
        yield return Row("null initializer", "", "public string? Value { get; init; } = null;");
        yield return Row("default initializer", "", "public int Value { get; init; } = default;");
        yield return Row("default exact type initializer", "", "public int Value { get; init; } = default(int);");
        yield return Row("nullable default initializer", "", "public string? Value { get; init; } = default;");
        yield return Row("nullable value exact default initializer", "", "public int? Value { get; init; } = default(int?);");
        yield return Row("nullable value null initializer", "", "public int? Value { get; init; } = null;");
        yield return Row("static factory method", "", "public bool Value { get; init; } = false; public static RowThing Create(bool value) => new() { Value = value };");
        yield return Row("abstract get-only override", """
            public abstract record RowBase : IEntry
            {
                public abstract string Kind { get; }
            }
            """,
            """public bool Value { get; init; } = false; public override string Kind => "x";""", baseType: "RowBase");
    }

    public static IEnumerable<object[]> RefusedForms()
    {
        static object[] Row(string label, string definitions, string baseType, string members, string typeName, string member, string suggestion) =>
            [label, PackageSource(definitions, baseType, members), typeName, member, suggestion];

        static object[] Raw(string label, string body, string typeName, string member, string suggestion) =>
            [label, RawSource(body), typeName, member, suggestion];

        // Initializer forms.
        yield return Row("list without initializer", "", "IEntry", "public IReadOnlyList<string> Value { get; init; }",
            "RowThing", "Value", "= []");
        yield return Row("list new List", "", "IEntry", "public IReadOnlyList<string> Value { get; init; } = new List<string>();",
            "RowThing", "Value", "= []");
        yield return Row("list nonempty constants without default", "", "IEntry", """public IReadOnlyList<string> Value { get; init; } = ["a"];""",
            "RowThing", "Value", "= []");
        yield return Row("list new List with default", """
            public static class Seed
            {
                public static string[] All { get; } = ["x"];
            }
            """, "IEntry", """[Default("a")] public IReadOnlyList<string> Value { get; init; } = new List<string>(Seed.All) { "a" };""",
            "RowThing", "Value", "= []");
        yield return Row("list nonempty plain objects", RowMeta, "IEntry",
            "public IReadOnlyList<RowMeta> Value { get; init; } = [new RowMeta()];", "RowThing", "Value", "= []");
        yield return Row("list mismatch default", "", "IEntry", """[Default("a")] public IReadOnlyList<string> Value { get; init; } = ["b"];""",
            "RowThing", "Value", "= []");
        yield return Row("object subclass", RowMeta + """
            public sealed record SpecialMeta : RowMeta;
            """, "IEntry", "public RowMeta Value { get; init; } = new SpecialMeta();",
            "RowThing", "Value", "= new RowMeta()");
        yield return Row("object new with arguments", """
            public sealed record RowArgs
            {
                public string Text { get; init; } = "";
                public RowArgs() { }
                public RowArgs(string text) { Text = text; }
            }
            """, "IEntry", """public RowArgs Value { get; init; } = new RowArgs("x");""",
            "RowThing", "Value", "new()");
        yield return Row("object new with initializer", RowMeta, "IEntry",
            """public RowMeta Value { get; init; } = new RowMeta { Label = "x" };""", "RowThing", "Value", "new()");
        yield return Row("implicit new with initializer", RowMeta, "IEntry",
            """public RowMeta Value { get; init; } = new() { Label = "x" };""", "RowThing", "Value", "new()");
        yield return Row("object new with invalid object", """
            public sealed record RowMeta
            {
                public bool On { get; init; } = true;
            }
            """, "IEntry", "public RowMeta Value { get; init; } = new();",
            "RowMeta", "On", "match the default the site records");
        yield return Row("nonnullable default initializer", "", "IEntry", "public string Value { get; init; } = default;",
            "RowThing", "Value", "nullable or required");
        yield return Row("static field initializer", "", "IEntry",
            "public bool Value { get; init; } = DefaultOn; private static bool DefaultOn = true;", "RowThing", "Value", "constant");
        yield return Row("method call initializer", "", "IEntry",
            "public bool Value { get; init; } = Make(); private static bool Make() => true;", "RowThing", "Value", "constant");
        yield return Row("nullable default of underlying type", "", "IEntry", "public int? Value { get; init; } = default(int);",
            "RowThing", "Value", "= null");
        yield return Row("nullable non-null initializer", "", "IEntry", """public string? Value { get; init; } = "";""",
            "RowThing", "Value", "= null");
        yield return Row("default mismatch", "", "IEntry", "[Default(true)] public bool Value { get; init; } = false;",
            "RowThing", "Value", "match [Default");
        yield return Row("missing default", "", "IEntry", "public string Value { get; init; }",
            "RowThing", "Value", "make it nullable or required");
        yield return Row("enum nonzero initializer", "public enum RowKind { Plain = 5, Friendly = 0 }", "IEntry",
            "public RowKind Value { get; init; } = RowKind.Plain;", "RowThing", "Value", "enum member with value 0");
        yield return Row("enum without zero member", "public enum RowKind { First = 1, Second = 2 }", "IEntry",
            "public RowKind Value { get; init; }", "RowThing", "Value", "no member with value 0");

        // Constructor and base-chain forms.
        yield return Row("abstract stored property", """
            public abstract record RowBase : IEntry
            {
                public abstract bool On { get; init; }
            }
            """, "IEntry", "public bool Value { get; init; } = false;",
            "RowBase", "On", "abstract property");
        yield return Row("public base record without a derived type", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = true;
            }
            """, "IEntry", "public bool Value { get; init; } = false;",
            "RowBase", "On", "match the default the site records");
        yield return Row("override field", """
            public abstract record RowBase : IEntry
            {
                public virtual bool On { get; init; } = false;
            }
            """, "RowBase", "public bool Value { get; init; } = false; public override bool On { get; init; } = false;",
            "RowThing", "On", "redeclared");
        yield return Row("new field", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = false;
            }
            """, "RowBase", "public bool Value { get; init; } = false; public new bool On { get; init; } = false;",
            "RowThing", "On", "redeclared");
        yield return Row("hand-written accessor", "", "IEntry",
            "private bool _on = true; public bool On { get => _on; init => _on = value; } public bool Value { get; init; } = false;",
            "RowThing", "On", "auto-property");
        yield return Row("declared public parameterless constructor", "", "IEntry",
            "public bool Value { get; init; } = false; public RowThing() { }",
            "RowThing", "Value", "static factory method");
        yield return Row("component declared constructor", """
            [Component("rowComponent")]
            public sealed record RowComponent : IComponent
            {
                public bool On { get; init; } = false;
                public RowComponent() { On = true; }
            }
            """, "IEntry", "public bool Value { get; init; } = false;",
            "RowComponent", "On", "static factory method");
        yield return Row("plain object declared constructor", """
            public sealed record RowMeta
            {
                public bool On { get; init; } = false;
                public RowMeta() { On = true; }
            }
            """, "IEntry", "public RowMeta Value { get; init; } = new();",
            "RowMeta", "On", "static factory method");
        yield return Row("constructor expression body", "", "IEntry",
            "public bool Value { get; init; } = false; public RowThing() => Value = true;",
            "RowThing", "Value", "static factory method");
        yield return Row("arguments to this", "", "IEntry",
            "public bool Value { get; init; } = false; public RowThing() : this(true) { } public RowThing(bool value) { Value = value; }",
            "RowThing", "Value", "initializer");
        yield return Row("arguments to base", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = false;
                protected RowBase(bool on) { On = on; }
            }
            """, "RowBase", "public bool Value { get; init; } = false; public RowThing() : base(true) { }",
            "RowThing", "Value", "static factory method");
        yield return Row("base optional parameter", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = false;
                protected RowBase(bool on = true) { On = on; }
            }
            """, "RowBase", "public bool Value { get; init; } = false; public RowThing() { }",
            "RowBase", "On", "static factory method");
        yield return Row("base params parameter", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = false;
                protected RowBase(params string[] x) { On = true; }
            }
            """, "RowBase", "public bool Value { get; init; } = false; public RowThing() { }",
            "RowBase", "On", "static factory method");
        yield return Row("base initializer mismatch", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = true;
            }
            """, "RowBase", "public bool Value { get; init; } = false;",
            "RowBase", "On", "match the default the site records");
        yield return Row("base parameterless body statements", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = false;
                protected RowBase() { On = true; }
            }
            """, "RowBase", "public bool Value { get; init; } = false;",
            "RowBase", "On", "static factory method");
        yield return Raw("public base record without a derived type", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = false;
                protected RowBase(bool on = true) { On = on; }
            }
            """, "RowBase", "On", "static factory method");
        yield return Raw("private base constructor with nested derived", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = false;
                private RowBase() { On = true; }
                [Entry("rowThing")]
                public sealed record RowThing : RowBase
                {
                    [Title] public string Name { get; init; } = "";
                    public bool Value { get; init; } = false;
                }
            }
            """, "RowBase", "On", "static factory method");
        yield return Raw("private base parameterless and protected optional parameter", """
            public abstract record RowBase : IEntry
            {
                public bool On { get; init; } = false;
                private RowBase() { }
                protected RowBase(bool on = true) { On = on; }
            }
            [Entry("rowThing")]
            public sealed record RowThing : RowBase
            {
                [Title] public string Name { get; init; } = "";
                public bool Value { get; init; } = false;
            }
            """, "RowBase", "On", "static factory method");
        yield return Raw("record empty primary constructor", """
            [Entry("rowThing")]
            public sealed record RowThing() : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public bool Value { get; init; } = false;
            }
            """, "RowThing", "Value", "static factory method");
        yield return Raw("user declared copy constructor", """
            [Entry("rowThing")]
            public sealed record RowThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public bool Value { get; init; } = false;
                protected RowThing(RowThing original) { Value = !original.Value; }
            }
            """, "RowThing", "Value", "static factory method");
        yield return Raw("positional record entry", """
            [Entry("rowThing")]
            public sealed record RowThing(bool On = true) : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public bool Value { get; init; } = false;
            }
            """, "RowThing", "On", "static factory method");
        yield return Raw("positional base record", """
            public abstract record RowBase(bool On = true) : IEntry;
            [Entry("rowThing")]
            public sealed record RowThing : RowBase
            {
                [Title] public string Name { get; init; } = "";
                public bool Value { get; init; } = false;
            }
            """, "RowBase", "On", "static factory method");
        yield return Raw("positional base record through middle", """
            public abstract record RowBase(bool On = true) : IEntry;
            public abstract record RowMiddle : RowBase;
            [Entry("rowThing")]
            public sealed record RowThing : RowMiddle
            {
                [Title] public string Name { get; init; } = "";
                public bool Value { get; init; } = false;
            }
            """, "RowBase", "On", "static factory method");
        yield return Raw("positional base record with primary constructor", """
            public abstract record RowBase(bool On = true) : IEntry;
            [Entry("rowThing")]
            public sealed record RowThing() : RowBase
            {
                [Title] public string Name { get; init; } = "";
                public bool Value { get; init; } = false;
            }
            """, "RowBase", "On", "static factory method");
    }

    [Fact]
    public void Every_field_kind_has_a_row_in_AcceptedForms()
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in AcceptedForms())
        {
            var label = (string)row[0];
            var definitions = (string)row[1];
            var baseType = (string)row[2];
            var members = (string)row[3];
            var fieldKey = (string)row[4];
            var compareKey = (string)row[5];
            var declaration = (string)row[6];
            if (fieldKey.Length == 0)
            {
                continue;
            }
            var packageSource = PackageSource(definitions, baseType, members, declaration);
            var packageRun = GeneratorHarness.RunGenerator(new ModelGenerator(), packageSource);
            Assert.True(packageRun.GeneratorDiagnostics.All(d => d.Severity != DiagnosticSeverity.Error),
                $"{label}: the package build refused it: {string.Join("; ", packageRun.GeneratorDiagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture)))}");
            var compiled = GeneratorHarness.CompileAssemblyImage("Sample.Package." + Guid.NewGuid().ToString("N"), packageSource);
            var siteRun = GeneratorHarness.RunGenerator(new ModelGenerator(), [compiled.Reference], SiteFor(CheckKeyFor(compareKey)));
            Assert.DoesNotContain(siteRun.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
            var manifest = ManifestJson(siteRun);
            var type = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == compareKey)!;
            var actual = (string)type["fields"]!.AsArray().Single(f => (string?)f!["key"] == fieldKey)!["kind"]!;
            covered.Add(actual);
        }
        var expected = Enum.GetValues<Aronia.Schema.FieldKind>()
            .Select(kind => char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..])
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(expected.Order(StringComparer.Ordinal), covered.Order(StringComparer.Ordinal));
    }

    private sealed class RowContext(string packageName, byte[] packageImage) : AssemblyLoadContext(isCollectible: true)
    {
        private Assembly? _package;

        protected override Assembly? Load(AssemblyName assemblyName) =>
            assemblyName.Name == packageName ? _package : null;

        public Assembly LoadPackage() => _package ??= LoadFromStream(new MemoryStream(packageImage));

        public Assembly LoadSite(byte[] image) => LoadFromStream(new MemoryStream(image));
    }

    private static void CompareNewInstance(GeneratorHarness.Run siteRun, string packageName, byte[] packageImage, string compareKey, string label)
    {
        using var stream = new MemoryStream();
        var emitted = siteRun.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        var context = new RowContext(packageName, packageImage);
        try
        {
            var packageAssembly = context.LoadPackage();
            var siteAssembly = context.LoadSite(stream.ToArray());
            var modelType = siteAssembly.GetType("Sample.Model.PackageModel")!;
            var model = (Aronia.ContentModel)modelType.GetProperty("Model")!.GetValue(null)!;
            _ = compareKey;
            var differences = Aronia.Testing.ContentPackageDefaults.Compare(packageAssembly, model);
            Assert.True(differences.Count == 0, $"{label}: {string.Join("; ", differences)}");
        }
        finally
        {
            context.Unload();
        }
    }

    private static readonly string[] PackageNames = ["Acme.Package", "Aronia.Package"];

    [Theory]
    [MemberData(nameof(AcceptedForms))]
    public void An_accepted_package_form_has_the_value_the_site_records(string label, string definitions, string baseType, string members, string fieldKey, string compareKey, string declaration)
    {
        _ = fieldKey;
        var packageSource = PackageSource(definitions, baseType, members, declaration);
        foreach (var prefix in PackageNames)
        {
            var packageName = prefix + "." + Guid.NewGuid().ToString("N");
            var packageRun = GeneratorHarness.RunGeneratorInAssembly(packageName, new ModelGenerator(), packageSource);
            Assert.True(packageRun.GeneratorDiagnostics.All(d => d.Severity != DiagnosticSeverity.Error),
                $"{label} ({prefix}): the package build refused it: {string.Join("; ", packageRun.GeneratorDiagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture)))}");

            var compiled = GeneratorHarness.CompileAssemblyImage(packageName, packageSource);
            var site = SiteFor(CheckKeyFor(compareKey));
            var runs = new List<GeneratorHarness.Run>();
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
                Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
                Assert.Empty(run.CompileErrors);
                runs.Add(run);
                CompareNewInstance(run, packageName, compiled.Image, compareKey, $"{label} ({prefix}, {kind})");
            }
            Assert.Equal(runs[0].Source("aronia.schema.g.cs"), runs[1].Source("aronia.schema.g.cs"));
            Assert.Equal(runs[0].Source("aronia.schema.g.cs"), runs[2].Source("aronia.schema.g.cs"));
        }
    }

    [Theory]
    [MemberData(nameof(RefusedForms))]
    public void A_refused_package_form_names_the_type_and_member_and_says_what_to_write(string label, string source, string typeName, string member, string suggestion)
    {
        foreach (var prefix in PackageNames)
        {
            var packageName = prefix + "." + Guid.NewGuid().ToString("N");
            var run = GeneratorHarness.RunGeneratorInAssembly(packageName, new ModelGenerator(), source);
            var errors = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(errors.Count > 0, $"{label} ({prefix}): expected ARN0044, got: {string.Join(" | ", run.GeneratorDiagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture)))}");
            var messages = errors.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
            Assert.Contains(messages, message =>
                message.Contains(typeName, StringComparison.Ordinal) &&
                message.Contains(member, StringComparison.Ordinal) &&
                message.Contains(suggestion, StringComparison.Ordinal));

            var compiled = GeneratorHarness.CompileAssemblyImage(packageName, source);
            var included = source.Contains("record RowThing", StringComparison.Ordinal) || source.Contains("class RowThing", StringComparison.Ordinal) ? "RowThing" : "RowBase";
            var site = SiteFor(included);
            var seen = new List<string>();
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var siteRun = GeneratorHarness.RunGeneratorAllowingCompileErrors(new ModelGenerator(), [reference], site);
                seen.Add(string.Join("\n", siteRun.GeneratorDiagnostics
                    .Select(d => $"{d.Id}|{d.Severity}|{d.GetMessage(CultureInfo.InvariantCulture)}")
                    .Order(StringComparer.Ordinal)));
                _ = kind;
            }
            Assert.Equal(seen[0], seen[1]);
            Assert.Equal(seen[0], seen[2]);
        }
    }

    [Fact]
    public void An_abstract_stored_property_gives_one_error_without_suggesting_an_initializer()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            [assembly: ContentPackage("row")]
            namespace Sample.Package;
            public abstract record RowBase : IEntry
            {
                public abstract bool On { get; init; }
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        var message = error.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("RowBase.On", message, StringComparison.Ordinal);
        Assert.Contains("abstract property", message, StringComparison.Ordinal);
        Assert.DoesNotContain("initializer", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_package_allows_an_enum_without_a_zero_member_when_required_nullable_or_default()
    {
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
    public void A_site_types_lists_record_empty_and_report_missing_initializers()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            public sealed record SiteMeta { public string? Text { get; init; } }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public IReadOnlyList<SiteMeta> Items { get; init; } = [];
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Contains("\"default\": []", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);

        var missing = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public IReadOnlyList<string> Values { get; init; }
            }
            """);
        var error = Assert.Single(missing.GeneratorDiagnostics);
        Assert.Equal("ARN0012", error.Id);
        Assert.Equal("The property 'Values' is optional but has no default the manifest can record: mark it 'required', make it nullable, or give it a constant initializer", error.GetMessage(CultureInfo.InvariantCulture));

        var missingObjects = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            public sealed record SiteMeta { public string? Text { get; init; } }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public IReadOnlyList<SiteMeta> Items { get; init; }
            }
            """);
        var objectError = Assert.Single(missingObjects.GeneratorDiagnostics);
        Assert.Equal("ARN0012", objectError.Id);
        Assert.Equal("The property 'Items' is optional but has no default the manifest can record: mark it 'required', or give it '= []'", objectError.GetMessage(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("[Default(0)]")]
    [InlineData("[Default(Other.A)]")]
    public void A_default_on_an_enum_field_must_be_a_member_of_the_fields_own_enum(string attribute)
    {
        var source = $$"""
            using Aronia;
            namespace Sample.Model;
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
        Assert.Contains("an enum field wants a member of Tone", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }
}
