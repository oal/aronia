using System.Globalization;
using System.Reflection;
using Aronia.Schema;

namespace Aronia.Generators.Tests;

/// <summary>
/// The three list kinds whose only default is the empty list: every combination of getter, base declaration
/// and own [Default] either records what a new instance holds, or reports a diagnostic whose advice builds.
/// </summary>
public sealed class ListDefaultMatrixTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        public sealed record Setting
        {
            public bool On { get; init; }
        }
        [Component("note")] public sealed partial record Note : IComponent
        {
            public string? Text { get; init; }
        }
        [Entry("target")] public sealed partial record Target : IEntry
        {
            [Title] public string? Name { get; init; }
        }
        """;

    private static GeneratorHarness.Run Run(string declarations) =>
        GeneratorHarness.RunGenerator(new ModelGenerator(), Header + "\n" + declarations);

    private static string ManifestOf(string source)
    {
        var start = source.IndexOf("ManifestJson = \"\"\"\"\n", StringComparison.Ordinal) + "ManifestJson = \"\"\"\"\n".Length;
        return source[start..source.IndexOf("\"\"\"\";", start, StringComparison.Ordinal)];
    }

    private static ContentSchema Schema(GeneratorHarness.Run run) => ContentSchema.Parse(ManifestOf(run.Source("aronia.schema.g.cs")));

    private static string RunProbe(GeneratorHarness.Run run)
    {
        using var stream = new MemoryStream();
        var emitted = run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        var assembly = Assembly.Load(stream.ToArray());
        return (string)assembly.GetType("Sample.Model.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
    }

    private static void AssertRecordsEmptyList(GeneratorHarness.Run run)
    {
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("[]", Schema(run).FindType("thing")!.FindField("x")!.Manifest.Default!.ToJsonString());
        Assert.Equal("0", RunProbe(run));
    }

    public static IEnumerable<object[]> Cells()
    {
        (string Kind, string Type, string NonEmpty)[] kinds =
        [
            ("objects", "IReadOnlyList<Setting>", "[new Setting { On = true }]"),
            ("refs", "Refs<Target>", "[new Ref<Target>(Guid.Empty)]"),
            ("components", "Components<Note>", "[new Component<Note>(new Note())]"),
        ];
        string[] getters = ["none", "field", "base", "other"];
        string[] bases = ["none", "abstract", "empty", "nonEmpty", "otherType"];
        foreach (var (kind, type, nonEmpty) in kinds)
        {
            foreach (var getter in getters)
            {
                foreach (var baseState in bases)
                {
                    // base.X needs a same-typed base property that is not abstract.
                    if (getter == "base" && baseState is "none" or "abstract" or "otherType")
                    {
                        continue;
                    }
                    foreach (var ownDefault in new[] { false, true })
                    {
                        yield return [kind, type, nonEmpty, getter, baseState, ownDefault];
                    }
                }
            }
        }
    }

    private static string? BaseDeclaration(string baseState, string type, string nonEmpty) => baseState switch
    {
        "none" => null,
        "abstract" => $"public abstract record BaseThing {{ public abstract {type} X {{ get; init; }} }}",
        "empty" => $"public abstract record BaseThing {{ public virtual {type} X {{ get; init; }} = []; }}",
        "nonEmpty" => $"public abstract record BaseThing {{ public virtual {type} X {{ get; init; }} = {nonEmpty}; }}",
        "otherType" => "public abstract record BaseThing { public virtual string X { get; init; } = \"base\"; }",
        _ => throw new ArgumentOutOfRangeException(nameof(baseState)),
    };

    private static string Modifier(string baseState) => baseState switch
    {
        "none" => "",
        "otherType" => "new ",
        _ => "override ",
    };

    private static string Declaration(string type, string modifier, string getter, string nonEmpty, bool ownDefault)
    {
        var attribute = ownDefault ? "[Default(1)] " : "";
        return getter switch
        {
            "none" => $"{attribute}public {modifier}{type} X {{ get; init; }} = [];",
            "field" => $"{attribute}public {modifier}{type} X {{ get => field; init; }} = [];",
            "base" => $"{attribute}public {modifier}{type} X {{ get => base.X; init => base.X = value; }}",
            "other" => $"{attribute}public {modifier}{type} X {{ get => field.Count == 0 ? {nonEmpty} : field; init; }} = [];",
            _ => throw new ArgumentOutOfRangeException(nameof(getter)),
        };
    }

    private static string Source(string? baseDeclaration, string declaration) => $$"""
        {{(baseDeclaration is null ? "" : baseDeclaration + "\n")}}[Entry("thing")]
        public sealed partial record Thing : {{(baseDeclaration is null ? "IEntry" : "BaseThing, IEntry")}}
        {
            [Title] public string? Name { get; init; }
            {{declaration}}
        }
        public static class Probe
        {
            public static string Run() => new Thing { Name = "x" }.X.Count.ToString();
        }
        """;

    private static string AutoProperty(string type, string modifier) => $"public {modifier}{type} X {{ get; init; }} = [];";

    [Theory]
    [MemberData(nameof(Cells))]
    public void Every_list_kind_getter_base_and_Default_cell_either_records_the_instance_value_or_has_buildable_advice(
        string kind, string type, string nonEmpty, string getter, string baseState, bool ownDefault)
    {
        _ = kind;
        var baseDeclaration = BaseDeclaration(baseState, type, nonEmpty);
        var modifier = Modifier(baseState);
        var declaration = Declaration(type, modifier, getter, nonEmpty, ownDefault);
        var run = Run(Source(baseDeclaration, declaration));
        Assert.Empty(run.CompileErrors);

        var expectsDiagnostic = ownDefault || getter == "other" || getter == "base" && baseState != "empty";
        if (!expectsDiagnostic)
        {
            AssertRecordsEmptyList(run);
            return;
        }

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        if (ownDefault)
        {
            Assert.Equal("ARN0045", diagnostic.Id);
            if (getter is "none" or "field")
            {
                Assert.Contains("remove the attribute and write '= []'", message, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("remove the attribute and write it as an auto-property with '= []'", message, StringComparison.Ordinal);
            }
        }
        else if (getter == "other")
        {
            Assert.Equal("ARN0045", diagnostic.Id);
            Assert.Contains("auto-property", message, StringComparison.Ordinal);
            Assert.Contains("'= []'", message, StringComparison.Ordinal);
            var canReturnBase = baseState == "empty";
            if (canReturnBase)
            {
                Assert.Contains("return base.X", message, StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain("return base.X", message, StringComparison.Ordinal);
            }
        }
        else
        {
            Assert.Equal("ARN0012", diagnostic.Id);
            Assert.Equal("base", getter);
            Assert.Equal("nonEmpty", baseState);
            Assert.Contains("auto-property with '= []'", message, StringComparison.Ordinal);
        }

        string advised;
        if (message.Contains("remove the attribute and write it as an auto-property with '= []'", StringComparison.Ordinal))
        {
            advised = AutoProperty(type, modifier);
        }
        else if (message.Contains("remove the attribute and write '= []'", StringComparison.Ordinal))
        {
            advised = declaration.Replace("[Default(1)] ", "", StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("auto-property with '= []'", message, StringComparison.Ordinal);
            advised = AutoProperty(type, modifier);
        }
        AssertRecordsEmptyList(Run(Source(baseDeclaration, advised)));

        if (message.Contains("or return base.X", StringComparison.Ordinal))
        {
            var baseReturning = $"public {modifier}{type} X {{ get => base.X; init => base.X = value; }}";
            AssertRecordsEmptyList(Run(Source(baseDeclaration, baseReturning)));
        }
    }

    public static IEnumerable<object[]> ListKinds()
    {
        yield return ["objects", "IReadOnlyList<Setting>", "[new Setting { On = true }]"];
        yield return ["refs", "Refs<Target>", "[new Ref<Target>(Guid.Empty)]"];
        yield return ["components", "Components<Note>", "[new Component<Note>(new Note())]"];
    }

    [Theory]
    [MemberData(nameof(ListKinds))]
    public void A_non_override_custom_getter_with_an_initializer_is_refused_in_block_and_partial_form(
        string kind, string type, string nonEmpty)
    {
        _ = kind;
        foreach (var form in new[] { "block", "partial" })
        {
            var bad = form == "block"
                ? Run($$"""
                    [Entry("thing")]
                    public sealed partial record Thing : IEntry
                    {
                        [Title] public string? Name { get; init; }
                        public {{type}} X { get { _ = field; return {{nonEmpty}}; } init; } = [];
                    }
                    """)
                : Run($$"""
                    [Entry("thing")]
                    public sealed partial record Thing : IEntry
                    {
                        [Title] public string? Name { get; init; }
                        public partial {{type}} X { get; init; } = [];
                    }
                    public sealed partial record Thing
                    {
                        public partial {{type}} X { get => field.Count == 0 ? {{nonEmpty}} : field; init; }
                    }
                    """);
            Assert.Empty(bad.CompileErrors);
            var diagnostic = Assert.Single(bad.GeneratorDiagnostics);
            Assert.Equal("ARN0045", diagnostic.Id);
            var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
            Assert.Contains("auto-property", message, StringComparison.Ordinal);
            Assert.Contains("'= []'", message, StringComparison.Ordinal);

            var fixedRun = Run($$"""
                [Entry("thing")]
                public sealed partial record Thing : IEntry
                {
                    [Title] public string? Name { get; init; }
                    public {{type}} X { get; init; } = [];
                }
                public static class Probe
                {
                    public static string Run() => new Thing { Name = "x" }.X.Count.ToString();
                }
                """);
            AssertRecordsEmptyList(fixedRun);
        }
    }

    [Theory]
    [InlineData("objects", "IReadOnlyList<Setting>", "[new Setting { On = true }]")]
    [InlineData("refs", "Refs<Target>", "[new Ref<Target>(Guid.Empty)]")]
    [InlineData("components", "Components<Note>", "[new Component<Note>(new Note())]")]
    public void A_base_with_a_custom_getter_is_not_offered_as_base_X_and_the_auto_property_advice_builds(string kind, string type, string nonEmpty)
    {
        _ = kind;
        string Source(string declaration) => $$"""
            public abstract record BaseThing
            {
                private {{type}} _base = {{nonEmpty}};
                public virtual {{type}} X { get => _base; init => _base = value; }
            }
            [Entry("thing")]
            public sealed partial record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                {{declaration}}
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.X.Count.ToString();
            }
            """;
        var bad = Run(Source($$"""
            public override {{type}} X { get => field.Count == 0 ? {{nonEmpty}} : field; init; } = [];
            """));
        Assert.Empty(bad.CompileErrors);
        var diagnostic = Assert.Single(bad.GeneratorDiagnostics);
        Assert.Equal("ARN0045", diagnostic.Id);
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.DoesNotContain("return base.X", message, StringComparison.Ordinal);
        Assert.Contains("auto-property", message, StringComparison.Ordinal);
        Assert.Contains("'= []'", message, StringComparison.Ordinal);

        AssertRecordsEmptyList(Run(Source($"public override {type} X {{ get; init; }} = [];")));
    }

    /// <summary>The message on a getter that returns base.X speaks of the base's default, and its advice builds.</summary>
    [Theory]
    [MemberData(nameof(ListKinds))]
    public void A_getter_that_returns_a_base_with_a_custom_getter_is_told_to_write_an_auto_property(string kind, string type, string nonEmpty)
    {
        _ = kind;
        var bases = $$"""
            public abstract record Root { public virtual {{type}} X { get; init; } = []; }
            public abstract record BaseThing : Root { public override {{type}} X { get => field.Count == 0 ? {{nonEmpty}} : field; init; } = []; }
            """;

        var run = Run(Source(bases, Declaration(type, "override ", "base", nonEmpty, ownDefault: false)));

        var message = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045").GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("it returns base.X, whose default can't be read: write it as an auto-property with '= []'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("or return base.X", message, StringComparison.Ordinal);
        AssertRecordsEmptyList(Run(Source(bases, AutoProperty(type, "override "))));
    }

    /// <summary>An override inherits its base's [Default], so writing it as an auto-property helps only once the attribute is gone.</summary>
    [Theory]
    [MemberData(nameof(ListKinds))]
    public void A_getter_that_returns_a_base_with_a_Default_is_told_to_remove_it_there(string kind, string type, string nonEmpty)
    {
        _ = kind;
        string[] bases =
        [
            $"public abstract record BaseThing {{ [Default(1)] public virtual {type} X {{ get; init; }} = []; }}",
            $"public abstract record BaseThing {{ [Default(1)] public virtual {type} X {{ get => field.Count == 0 ? {nonEmpty} : field; init; }} = []; }}",
            $$"""
            public abstract record Root { [Default(1)] public abstract {{type}} X { get; init; } }
            public abstract record BaseThing : Root { public override {{type}} X { get; init; } = []; }
            """,
            $$"""
            public abstract record Root { [Default(1)] public virtual {{type}} X { get; init; } = []; }
            public abstract record BaseThing : Root { public override {{type}} X { get => base.X; init => base.X = value; } }
            """,
        ];
        foreach (var source in bases)
        {
            var run = Run(Source(source, Declaration(type, "override ", "base", nonEmpty, ownDefault: false)));

            var message = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045").GetMessage(CultureInfo.InvariantCulture);
            Assert.Contains("remove the attribute from the base field, and write this one as an auto-property with '= []'", message, StringComparison.Ordinal);
            AssertRecordsEmptyList(Run(Source(source.Replace("[Default(1)] ", "", StringComparison.Ordinal), AutoProperty(type, "override "))));
        }
    }
}
