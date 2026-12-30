using System.Text.Json.Nodes;

namespace Aronia.Generators.Tests;

/// <summary>
/// One default table decides the manifest value, the generated serializer's fallback and the constructor check.
/// These pin the manifest and generated code for defaults that no snapshot spells out.
/// </summary>
public sealed class FieldDefaultsTests
{
    private const string DefaultsModel = """
        using System.Collections.Generic;
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        public enum Mood { Calm = 0, Happy = 1 }
        public sealed record Meta { public bool On { get; init; } = true; }
        [Component("quote")] public sealed partial record Quote : IComponent { public string? Text { get; init; } }
        [Entry("thing")]
        public sealed partial record Thing : IEntry
        {
            [Title] public required string Name { get; init; }
            public int Count { get; init; }
            public long Big { get; init; }
            public double Score { get; init; }
            public double Rate { get; init; } = 2E+20;
            public decimal Price { get; init; }
            public bool On { get; init; }
            public Slug Handle { get; init; }
            public Mood Tone { get; init; }
            public RichText<Quote> Body { get; init; } = RichText<Quote>.Empty;
            public IReadOnlyList<int> Counts { get; init; } = [1, 2];
            public IReadOnlyList<long> Bigs { get; init; } = [7L];
            public IReadOnlyList<double> Scores { get; init; } = [1.5, 2];
            public IReadOnlyList<decimal> Prices { get; init; } = [1.5m];
            public IReadOnlyList<bool> Flags { get; init; } = [true];
            public IReadOnlyList<Slug> Handles { get; init; } = ["hello-world"];
            public IReadOnlyList<Mood> Tones { get; init; } = [Mood.Happy];
            public Meta Details { get; init; } = new();
        }
        """;

    [Fact]
    public void Scalar_list_object_and_rich_text_defaults_match_between_manifest_and_serializer()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), DefaultsModel);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);

        var manifest = Manifest(run);
        Assert.Equal("0", FieldDefault(manifest, "thing", "count")!.ToJsonString());
        Assert.Equal("0", FieldDefault(manifest, "thing", "big")!.ToJsonString());
        Assert.Equal("0", FieldDefault(manifest, "thing", "score")!.ToJsonString());
        Assert.Equal("2E+20", FieldDefault(manifest, "thing", "rate")!.ToJsonString());
        Assert.Equal("\"0\"", FieldDefault(manifest, "thing", "price")!.ToJsonString());
        Assert.Equal("false", FieldDefault(manifest, "thing", "on")!.ToJsonString());
        Assert.Equal("\"\"", FieldDefault(manifest, "thing", "handle")!.ToJsonString());
        Assert.Equal("\"calm\"", FieldDefault(manifest, "thing", "tone")!.ToJsonString());
        Assert.Equal("{\"type\":\"doc\",\"attrs\":{\"schemaVersion\":1},\"content\":[]}", FieldDefault(manifest, "thing", "body")!.ToJsonString());
        Assert.Equal("[1,2]", FieldDefault(manifest, "thing", "counts")!.ToJsonString());
        Assert.Equal("[7]", FieldDefault(manifest, "thing", "bigs")!.ToJsonString());
        Assert.Equal("[1.5,2]", FieldDefault(manifest, "thing", "scores")!.ToJsonString());
        Assert.Equal("[\"1.5\"]", FieldDefault(manifest, "thing", "prices")!.ToJsonString());
        Assert.Equal("[true]", FieldDefault(manifest, "thing", "flags")!.ToJsonString());
        Assert.Equal("[\"hello-world\"]", FieldDefault(manifest, "thing", "handles")!.ToJsonString());
        Assert.Equal("[\"happy\"]", FieldDefault(manifest, "thing", "tones")!.ToJsonString());
        Assert.Equal("{\"on\":true}", FieldDefault(manifest, "thing", "details")!.ToJsonString());

        var generated = run.Source("SampleModel.Model.g.cs");
        Assert.Contains("Count = global::Aronia.Serialization.FieldJson.ToInt32(fields, \"count\") ?? 0,", generated, StringComparison.Ordinal);
        Assert.Contains("Big = global::Aronia.Serialization.FieldJson.ToInt64(fields, \"big\") ?? 0L,", generated, StringComparison.Ordinal);
        Assert.Contains("Score = global::Aronia.Serialization.FieldJson.ToDouble(fields, \"score\") ?? 0.0,", generated, StringComparison.Ordinal);
        Assert.Contains("Rate = global::Aronia.Serialization.FieldJson.ToDouble(fields, \"rate\") ?? 2E+20d,", generated, StringComparison.Ordinal);
        Assert.Contains("Price = global::Aronia.Serialization.FieldJson.ToDecimal(fields, \"price\") ?? 0m,", generated, StringComparison.Ordinal);
        Assert.Contains("On = global::Aronia.Serialization.FieldJson.ToBoolean(fields, \"on\") ?? false,", generated, StringComparison.Ordinal);
        Assert.Contains("Handle = global::Aronia.Serialization.FieldJson.ToSlug(fields, \"handle\") ?? new global::Aronia.Slug(\"\"),", generated, StringComparison.Ordinal);
        Assert.Contains("Tone = global::Aronia.Serialization.FieldJson.ToEnum(fields, \"tone\", MoodFromKey) ?? global::Sample.Model.Mood.Calm,", generated, StringComparison.Ordinal);
        Assert.Contains("?? global::Aronia.RichText<global::Sample.Model.Quote>.Empty,", generated, StringComparison.Ordinal);
        Assert.Contains(": new int[] { 1, 2 },", generated, StringComparison.Ordinal);
        Assert.Contains(": new long[] { 7L },", generated, StringComparison.Ordinal);
        Assert.Contains(": new double[] { 1.5d, 2.0 },", generated, StringComparison.Ordinal);
        Assert.Contains(": new decimal[] { 1.5m },", generated, StringComparison.Ordinal);
        Assert.Contains(": new bool[] { true },", generated, StringComparison.Ordinal);
        Assert.Contains(": new global::Aronia.Slug[] { new global::Aronia.Slug(\"hello-world\") },", generated, StringComparison.Ordinal);
        Assert.Contains(": new global::Sample.Model.Mood[] { global::Sample.Model.Mood.Happy },", generated, StringComparison.Ordinal);
        Assert.Contains("?? new global::Sample.Model.Meta(),", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_enum_assignments_compare_member_keys_and_the_zero_default()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            public enum Mood { [EnumKey("happy")] Glad = 0, [EnumKey("sad")] Blue = 1 }
            [Entry("quiet")]
            public sealed partial record Quiet : IEntry
            {
                [Title] public string? Name { get; init; }
                public Mood Tone { get; init; }
                public Quiet() { Tone = Mood.Glad; }
            }
            [Entry("defaulted")]
            public sealed partial record Defaulted : IEntry
            {
                [Title] public string? Name { get; init; }
                public Mood Tone { get; init; }
                public Defaulted() { Tone = default; }
            }
            [Entry("loud")]
            public sealed partial record Loud : IEntry
            {
                [Title] public string? Name { get; init; }
                public Mood Tone { get; init; }
                public Loud() { Tone = Mood.Blue; }
            }
            """);

        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("Loud", warning.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("Tone", warning.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("\"default\": \"happy\"", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void Default_attributes_and_getter_classification_agree_on_the_manifest_default()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public enum Mood { Calm = 0, Happy = 1 }
            public abstract record BaseThing
            {
                public virtual bool Flag { get; init; } = true;
                public virtual int Count { get; init; } = 5;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                [Default("subtitle")] public string Subtitle { get; init; } = "subtitle";
                [Default(Mood.Happy)] public Mood Tone { get; init; } = Mood.Happy;
                [Default("a", "b")] public IReadOnlyList<string> Tags { get; init; } = ["a", "b"];
                public override bool Flag { get => base.Flag; init => base.Flag = value; }
                [Default(8)] public override int Count { get => base.Count + 1; init => base.Count = value; }
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = Manifest(run);
        Assert.Equal("\"subtitle\"", FieldDefault(manifest, "thing", "subtitle")!.ToJsonString());
        Assert.Equal("\"happy\"", FieldDefault(manifest, "thing", "tone")!.ToJsonString());
        Assert.Equal("[\"a\",\"b\"]", FieldDefault(manifest, "thing", "tags")!.ToJsonString());
        Assert.Equal("true", FieldDefault(manifest, "thing", "flag")!.ToJsonString());
        Assert.Equal("8", FieldDefault(manifest, "thing", "count")!.ToJsonString());
    }

    [Fact]
    public void A_positional_list_starts_empty_while_a_positional_Default_is_refused()
    {
        var plain = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("thing")] public sealed record Thing(IReadOnlyList<string> Tags) : IEntry
            {
                public Thing() : this([]) { }
                [Title] public required string Name { get; init; }
            }
            """);
        Assert.Empty(plain.GeneratorDiagnostics);
        Assert.Equal("[]", FieldDefault(Manifest(plain), "thing", "tags")!.ToJsonString());

        var refused = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("thing")] public sealed record Thing([property: Default("a")] IReadOnlyList<string> Tags) : IEntry
            {
                public Thing() : this(["a"]) { }
                [Title] public required string Name { get; init; }
            }
            """);
        var diagnostic = Assert.Single(refused.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("ordinary property", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_compound_and_coalescing_assignments_keep_or_break_the_default()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("quiet")]
            public sealed record Quiet : IEntry
            {
                [Title] public string? Name { get; init; }
                public int Count { get; set; }
                public bool Off { get; set; }
                public string? Note { get; set; }
                public Quiet()
                {
                    Count += 0;
                    Off |= false;
                    Note ??= null;
                }
            }
            [Entry("loud")]
            public sealed record Loud : IEntry
            {
                [Title] public string? Name { get; init; }
                public int Count { get; set; }
                public string? Note { get; set; }
                public Loud()
                {
                    Count += 1;
                    Note ??= "x";
                }
            }
            """);

        var warnings = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0052").ToList();
        Assert.Equal(2, warnings.Count);
        var messages = warnings.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Contains(messages, m => m.Contains("Loud", StringComparison.Ordinal) && m.Contains("Count", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("Loud", StringComparison.Ordinal) && m.Contains("Note", StringComparison.Ordinal));
    }

    [Fact]
    public void Package_initializers_are_checked_and_metadata_defaults_are_recorded()
    {
        const string Package = """
            using System.Collections.Generic;
            using Aronia;
            [assembly: ContentPackage("pkg")]
            namespace Pkg.Model;
            public enum Tone { Calm = 0, Happy = 1 }
            [Entry("pkgThing")]
            public sealed record PkgThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                [Default("fixed")] public string Label { get; init; } = "fixed";
                [Default(Tone.Happy)] public Tone Mood { get; init; } = Tone.Happy;
                public bool Enabled { get; init; }
                public IReadOnlyList<string> Tags { get; init; } = [];
            }
            """;
        var packageRun = GeneratorHarness.RunGenerator(new ModelGenerator(), Package);
        Assert.Empty(packageRun.GeneratorDiagnostics);
        var compiled = GeneratorHarness.CompileAssembly("Pkg.Package", Package);
        var siteRun = GeneratorHarness.RunGenerator(new ModelGenerator(), [compiled], """
            using Aronia;
            using Pkg.Model;
            namespace Sample.Model;
            [ContentModel(Include = typeof(PkgThing))] public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);
        Assert.DoesNotContain(siteRun.GeneratorDiagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var manifest = Manifest(siteRun);
        Assert.Equal("\"fixed\"", FieldDefault(manifest, "pkgThing", "label")!.ToJsonString());
        Assert.Equal("\"happy\"", FieldDefault(manifest, "pkgThing", "mood")!.ToJsonString());
        Assert.Equal("false", FieldDefault(manifest, "pkgThing", "enabled")!.ToJsonString());
        Assert.Equal("[]", FieldDefault(manifest, "pkgThing", "tags")!.ToJsonString());

        var badRun = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            [assembly: ContentPackage("pkg")]
            namespace Pkg.Bad;
            [Entry("pkgBad")]
            public sealed record PkgBad : IEntry
            {
                [Title] public string Name { get; init; } = "";
                [Default(true)] public bool Flag { get; init; } = false;
            }
            """);
        var error = Assert.Single(badRun.GeneratorDiagnostics, d => d.Id == "ARN0044");
        Assert.Contains("initializer doesn't match [Default", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("string", "{ get; init => field = value.Length > 0 ? value : \"x\"; }", "\"\"", "\"\"")]
    [InlineData("string", "{ get; set => field = value.Length > 0 ? value : \"x\"; }", "\"\"", "\"\"")]
    [InlineData("string", "{ get; init { field = value.Length > 0 ? value : \"x\"; } }", "\"\"", "\"\"")]
    [InlineData("string", "{ get; init { if (value.Length > 0) field = value; } }", "\"y\"", "\"y\"")]
    [InlineData("string", "{ get; init => _other = value; }", "\"y\"", "\"y\"")]
    [InlineData("int", "{ get; init => field = value + 1; }", "1", "1")]
    [InlineData("int", "{ get; init => field += value; }", "1", "1")]
    [InlineData("IReadOnlyList<Setting>", "{ get; init => field = [.. value, new Setting()]; }", "[]", "[]")]
    [InlineData("Refs<Target>", "{ get; init => field = value.Count > 0 ? value : [new Ref<Target>(Guid.Empty)]; }", "[]", "[]")]
    public void An_accessor_that_changes_the_value_makes_only_a_constructors_assignment_unknown(string type, string accessors, string initializer, string recorded)
    {
        string Source(string constructor) => $$$"""
            using System;
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public sealed record Setting { public bool On { get; init; } }
            [Entry("target")] public sealed partial record Target : IEntry { [Title] public string? Name { get; init; } }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                private object? _other;
                [Title] public string? Name { get; init; }
                public string Used() => _other?.ToString() ?? "";
                public {{{type}}} X {{{accessors}}} = {{{initializer}}};
                {{{constructor}}}
            }
            """;

        // The initializer sets the field without calling the accessor, so the default is known.
        var without = GeneratorHarness.RunGenerator(new ModelGenerator(), Source(""));
        Assert.Empty(without.CompileErrors);
        Assert.Empty(without.GeneratorDiagnostics);
        Assert.Equal(recorded, FieldDefault(Manifest(without), "thing", "x")!.ToJsonString());

        var assigned = GeneratorHarness.RunGenerator(new ModelGenerator(), Source($"public Thing() {{ X = {initializer}; }}"));
        Assert.Empty(assigned.CompileErrors);
        var warning = Assert.Single(assigned.GeneratorDiagnostics);
        Assert.Equal("ARN0052", warning.Id);
    }

    [Theory]
    [InlineData("{ get; init; }")]
    [InlineData("{ get => field; init => field = value; }")]
    [InlineData("{ get => field; set { field = value!; } }")]
    [InlineData("{ get; init => field = value ?? throw new System.ArgumentNullException(nameof(value)); }")]
    [InlineData("{ get; init => (field) = value; }")]
    public void An_accessor_that_stores_the_value_lets_a_constructor_assign_the_default(string accessors)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), $$$"""
            using System;
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public string? Name { get; init; }
                public string X {{{accessors}}} = "y";
                public Thing() { X = "y"; }
            }
            """);

        Assert.Empty(run.CompileErrors);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Equal("\"y\"", FieldDefault(Manifest(run), "thing", "x")!.ToJsonString());
    }

    [Theory]
    [InlineData("{ get => _x; init => _x = value; }", false)]
    [InlineData("{ get => this._x; init { _x = value; } }", false)]
    [InlineData("{ get => _x; init => _x = value.Trim(); }", true)]
    [InlineData("{ get => _x; init => _other = value; }", true)]
    public void A_field_with_its_own_variable_is_read_the_same_way(string accessors, bool warns)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), $$$"""
            using System;
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                private string _x = "y";
                private string _other = "";
                [Title] public string? Name { get; init; }
                public string Used() => _x + _other;
                [Default("y")] public string X {{{accessors}}}
                public Thing() { X = "y"; }
            }
            """);

        Assert.Empty(run.CompileErrors);
        Assert.Equal(warns ? ["ARN0052"] : [], run.GeneratorDiagnostics.Select(d => d.Id));
    }

    [Theory]
    [InlineData("init;", "init => base.X = value;", false)]
    [InlineData("init => field = value.Trim();", "init => base.X = value;", true)]
    [InlineData("init;", "init => base.X = value.Trim();", true)]
    public void An_override_that_assigns_the_base_follows_the_bases_accessor(string baseSetter, string setter, bool warns)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), $$$"""
            using System;
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public abstract record Above
            {
                [Title] public string? Name { get; init; }
                public virtual string X { get; {{{baseSetter}}} } = "y";
            }
            [Entry("thing")]
            public sealed record Thing : Above, IEntry
            {
                public override string X { get => base.X; {{{setter}}} }
                public Thing() { X = "y"; }
            }
            """);

        Assert.Empty(run.CompileErrors);
        Assert.Equal(warns ? ["ARN0052"] : [], run.GeneratorDiagnostics.Select(d => d.Id));
        Assert.Equal("\"y\"", FieldDefault(Manifest(run), "thing", "x")!.ToJsonString());
    }

    [Theory]
    [InlineData("{ get; init; }", "{ get; init => field = value + \"!\"; }", "X = \"y\";", true)]
    [InlineData("{ get; init; }", "{ get => base.X; init => base.X = value + \"!\"; }", "this.X = \"y\";", true)]
    [InlineData("{ get; init => field = value + \"!\"; }", "{ get; init; }", "X = \"y\";", false)]
    public void A_base_constructor_calls_the_overrides_accessor(string baseAccessors, string accessors, string assignment, bool warns)
    {
        var initializer = accessors.Contains("base.X", StringComparison.Ordinal) ? "" : " = \"y\";";
        var run = Defaults($$"""
            public abstract record Above
            {
                [Title] public string? Name { get; init; }
                public virtual string X {{baseAccessors}} = "y";
                protected Above() { {{assignment}} }
            }
            [Entry("thing")]
            public sealed record Thing : Above, IEntry
            {
                public override string X {{accessors}}{{initializer}}
            }
            """);
        Assert.Equal(warns ? ["ARN0052"] : [], run.GeneratorDiagnostics.Select(d => d.Id));
    }

    [Theory]
    [InlineData("base.X = \"y\";", false)]
    [InlineData("X = \"y\";", true)]
    public void Assigning_the_base_skips_the_overrides_accessor(string assignment, bool warns)
    {
        var run = Defaults($$"""
            public abstract record Above
            {
                [Title] public string? Name { get; init; }
                public virtual string X { get; init; } = "y";
            }
            [Entry("thing")]
            public sealed record Thing : Above, IEntry
            {
                public override string X { get => base.X; init => base.X = value + "!"; }
                public Thing() { {{assignment}} }
            }
            """);
        Assert.Equal(warns ? ["ARN0052"] : [], run.GeneratorDiagnostics.Select(d => d.Id));
    }

    [Theory]
    [InlineData("int X { get; init => field = value + 1; } = 1;", "X += 0;", true)]
    [InlineData("string X { get; init => field = value + \"!\"; } = \"y\";", "X += \"\";", true)]
    [InlineData("bool X { get; init => field = !value; } = true;", "X |= false;", true)]
    [InlineData("string? X { get; init => field = value ?? \"x\"; }", "X ??= null;", true)]
    [InlineData("string X { get; init => field = value + \"!\"; } = \"y\";", "X ??= \"y\";", false)]
    [InlineData("int X { get; init; } = 1;", "X += 0;", false)]
    public void Compound_assignments_call_the_accessor_too(string property, string assignment, bool warns)
    {
        var run = Defaults($$"""
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public string? Name { get; init; }
                public {{property}}
                public Thing() { {{assignment}} }
            }
            """);
        Assert.Equal(warns ? ["ARN0052"] : [], run.GeneratorDiagnostics.Select(d => d.Id));
    }

    [Fact]
    public void A_primary_constructors_argument_sets_the_field_without_the_accessor()
    {
        var run = Defaults("""
            public abstract record Above(int X)
            {
                [Title] public string? Name { get; init; }
                [Default(3)] public int X { get; init => field = value + 1; } = X;
            }
            [Entry("thing")] public sealed record Thing() : Above(3), IEntry { }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
    }

    [Fact]
    public void An_override_without_a_getter_is_reported_as_no_field()
    {
        var run = Defaults("""
            public abstract record Above
            {
                [Title] public string? Name { get; init; }
                public virtual string X { get; init; } = "y";
            }
            public abstract record Middle : Above
            {
                protected string Other { get; private set; } = "";
                public override string X { init => Other = value; }
            }
            [Entry("thing")]
            public sealed record Thing : Middle, IEntry
            {
                public override string X { get => base.X; init => base.X = value; }
                public Thing() { X = "y"; }
            }
            """);
        Assert.Contains("ARN0051", run.GeneratorDiagnostics.Select(d => d.Id));
    }

    [Fact]
    public void The_warning_says_to_move_the_value_to_the_initializer()
    {
        var run = Defaults("""
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public string? Name { get; init; }
                public string X { get; init => field = value.Trim(); } = "y";
                public Thing() { X = "y"; }
            }
            """);
        var message = Assert.Single(run.GeneratorDiagnostics).GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("remove this assignment", message, StringComparison.Ordinal);
    }

    private static GeneratorHarness.Run Defaults(string types)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), $$"""
            using System;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            {{types}}
            """);
        Assert.Empty(run.CompileErrors);
        return run;
    }

    private static JsonNode? FieldDefault(JsonObject manifest, string typeKey, string fieldKey) =>
        manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == typeKey)!["fields"]!.AsArray()
            .Single(f => (string?)f!["key"] == fieldKey)!["default"];

    private static JsonObject Manifest(GeneratorHarness.Run run)
    {
        var source = run.Source("aronia.schema.g.cs");
        var start = source.IndexOf("\"\"\"\"", StringComparison.Ordinal);
        var end = source.IndexOf("\"\"\"\"", start + 4, StringComparison.Ordinal);
        return JsonNode.Parse(source[(start + 4)..end])!.AsObject();
    }
}
