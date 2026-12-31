using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Generators.Tests;

/// <summary>
/// A content type's inherited fields (issue #859): an override keeps the base field's place and inherits the attributes it
/// does not repeat, while a new declaration keeps the place and uses only its own attributes. A field's default is what a
/// new instance holds, so an override without an initializer is the type's default rather than the base's initializer.
/// </summary>
public sealed class OverriddenFieldsTests
{
    private static string Source(string declarations) => """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using Aronia;
        [assembly: VisibilityGroup("members")]
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """ + "\n" + declarations;

    private static GeneratorHarness.Run Run(string declarations) => GeneratorHarness.RunGenerator(new ModelGenerator(), Source(declarations));

    private static string ManifestOf(string source)
    {
        var start = source.IndexOf("ManifestJson = \"\"\"\"\n", StringComparison.Ordinal) + "ManifestJson = \"\"\"\"\n".Length;
        return source[start..source.IndexOf("\"\"\"\";", start, StringComparison.Ordinal)];
    }

    private static ContentSchema Schema(GeneratorHarness.Run run) => ContentSchema.Parse(ManifestOf(run.Source("aronia.schema.g.cs")));

    private static string RunProbe(GeneratorHarness.Run run, string type, string method, params (string Name, byte[] Image)[] dependencies)
    {
        using var stream = new MemoryStream();
        var emitted = run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        if (dependencies.Length == 0)
        {
            var assembly = Assembly.Load(stream.ToArray());
            return (string)assembly.GetType(type)!.GetMethod(method)!.Invoke(null, null)!;
        }
        var images = dependencies.ToDictionary(d => d.Name, d => d.Image, StringComparer.Ordinal);
        var context = new AssemblyLoadContext("probe", isCollectible: true);
        try
        {
            context.Resolving += (loading, name) =>
                name.Name is { } assemblyName && images.TryGetValue(assemblyName, out var image)
                    ? loading.LoadFromStream(new MemoryStream(image))
                    : null;
            using var output = new MemoryStream(stream.ToArray());
            var assembly = context.LoadFromStream(output);
            return (string)assembly.GetType(type)!.GetMethod(method)!.Invoke(null, null)!;
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void Overrides_keep_the_base_field_order_and_read_the_most_derived_declaration()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool On { get; init; } = false;
                public virtual int Count { get; init; } = 1;
                public virtual string Note { get; init; } = "base";
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override bool On { get; init; } = true;
                public override int Count { get; init; } = 5;
                public override string Note { get; init; } = "derived";
                public string? Extra { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var thing = Schema(run).FindType("thing")!;
        Assert.Equal(["name", "on", "count", "note", "extra"], thing.Fields.Select(f => f.Key));
        Assert.Equal("true", thing.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("5", thing.FindField("count")!.Manifest.Default!.ToJsonString());
        Assert.Equal("\"derived\"", thing.FindField("note")!.Manifest.Default!.ToJsonString());
        Assert.False(thing.FindField("note")!.Manifest.Nullable);
    }

    [Fact]
    public void An_override_without_an_initializer_records_what_a_new_instance_holds()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool On { get; init; } = true;
                public virtual int Count { get; init; } = 7;
                public virtual bool WithInitializer { get; init; } = false;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override bool On { get; init; }
                public override int Count { get; init; }
                public override bool WithInitializer { get; init; } = true;
            }
            public static class Probe
            {
                public static string Run()
                {
                    var thing = new Thing { Name = "x" };
                    return thing.On + ":" + thing.Count + ":" + thing.WithInitializer;
                }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var thing = Schema(run).FindType("thing")!;
        Assert.Equal("false", thing.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("0", thing.FindField("count")!.Manifest.Default!.ToJsonString());
        Assert.Equal("true", thing.FindField("withInitializer")!.Manifest.Default!.ToJsonString());
        Assert.Equal("False:0:True", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void An_override_inherits_attributes_it_does_not_repeat_and_its_own_replaces_the_bases()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title, MaxLength(80), Display("Base name")] public virtual string? Name { get; init; }
                [Visibility("members")] public virtual string? Secret { get; init; }
                [PersonalData] public virtual string? Email { get; init; }
                [Localized] public virtual string? Bio { get; init; }
                [RenamedFrom("old"), Filterable] public virtual string? Label { get; init; }
                [Display("Lead", Placeholder = "Type")] public virtual string? Short { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override string? Name { get; init; }
                public override string? Secret { get; init; }
                public override string? Email { get; init; }
                public override string? Bio { get; init; }
                public override string? Label { get; init; }
                public override string? Short { get; init; }
            }
            [Entry("repeated")]
            public sealed record Repeated : BaseThing, IEntry
            {
                [MaxLength(20), Display("Own name")] public override string? Name { get; init; }
                [Visibility(Visibility.SignedIn)] public override string? Secret { get; init; }
                public override string? Email { get; init; }
                public override string? Bio { get; init; }
                public override string? Label { get; init; }
                public override string? Short { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var schema = Schema(run);
        var thing = schema.FindType("thing")!;
        Assert.Equal("name", thing.Manifest.TitleField);
        Assert.Equal(80, thing.FindField("name")!.Manifest.Constraints!.MaxLength);
        Assert.Equal("Base name", thing.FindField("name")!.Manifest.Label);
        Assert.Equal(["members"], thing.FindField("secret")!.Manifest.Visibility);
        Assert.True(thing.FindField("email")!.Manifest.PersonalData);
        Assert.True(thing.FindField("bio")!.Manifest.Localized);
        Assert.Equal(["old"], thing.FindField("label")!.Manifest.RenamedFrom);
        Assert.True(thing.FindField("label")!.Manifest.Filterable);
        Assert.Equal("Lead", thing.FindField("short")!.Manifest.Label);
        Assert.Equal("Type", thing.FindField("short")!.Manifest.Placeholder);

        var repeated = schema.FindType("repeated")!;
        Assert.Equal(20, repeated.FindField("name")!.Manifest.Constraints!.MaxLength);
        Assert.Equal("Own name", repeated.FindField("name")!.Manifest.Label);
        Assert.Equal(["signedIn"], repeated.FindField("secret")!.Manifest.Visibility);
    }

    [Fact]
    public void A_new_declaration_uses_only_its_own_default_and_attributes()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Visibility("members"), PersonalData, MaxLength(10)] public virtual string? Hidden { get; init; }
                public virtual string Note { get; init; } = "base";
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public new string? Hidden { get; init; }
                public new string Note { get; init; } = "own";
                [Display("Own label")] public new string Own { get; init; } = "own";
            }
            public static class Probe
            {
                public static string Run()
                {
                    var thing = new Thing { Name = "x" };
                    return thing.Note + ":" + thing.Own;
                }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Equal(2, run.GeneratorDiagnostics.Count(d => d.Id == "ARN0050"));
        var thing = Schema(run).FindType("thing")!;
        Assert.Null(thing.FindField("hidden")!.Manifest.Visibility);
        Assert.False(thing.FindField("hidden")!.Manifest.PersonalData);
        Assert.Null(thing.FindField("hidden")!.Manifest.Constraints?.MaxLength);
        Assert.Equal("\"own\"", thing.FindField("note")!.Manifest.Default!.ToJsonString());
        Assert.Equal("Own label", thing.FindField("own")!.Manifest.Label);
        Assert.Equal("own:own", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void Overrides_inherit_Visibility_and_PersonalData_while_new_declarations_do_not()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Visibility("members"), PersonalData] public virtual string? Email { get; init; }
            }
            [Entry("overridden")]
            public sealed record Overridden : BaseThing, IEntry
            {
                public override string? Email { get; init; }
            }
            [Entry("redeclared")]
            public sealed record Redeclared : BaseThing, IEntry
            {
                public new string? Email { get; init; }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Equal(2, run.GeneratorDiagnostics.Count(d => d.Id == "ARN0050" && d.GetMessage().Contains("Redeclared.Email", StringComparison.Ordinal)));
        var schema = Schema(run);
        var overridden = schema.FindType("overridden")!.FindField("email")!.Manifest;
        Assert.Equal(["members"], overridden.Visibility);
        Assert.True(overridden.PersonalData);
        var redeclared = schema.FindType("redeclared")!.FindField("email")!.Manifest;
        Assert.Null(redeclared.Visibility);
        Assert.False(redeclared.PersonalData);
    }

    [Fact]
    public void More_than_two_levels_and_an_abstract_base_property_work_the_same_way()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool MiddleOnly { get; init; } = true;
                public abstract bool FromAbstract { get; init; }
            }
            public abstract record MiddleThing : BaseThing
            {
                public override bool MiddleOnly { get; init; } = false;
                public override bool FromAbstract { get; init; } = true;
            }
            [Entry("middle")]
            public sealed record Middle : MiddleThing, IEntry
            {
                public string? Extra { get; init; }
            }
            public abstract record OtherMiddle : BaseThing;
            [Entry("final")]
            public sealed record Final : OtherMiddle, IEntry
            {
                public override bool FromAbstract { get; init; } = true;
            }
            public static class Probe
            {
                public static string Run() => new Middle { Name = "m" }.MiddleOnly + ":" + new Middle { Name = "m" }.FromAbstract + ":" + new Final { Name = "f" }.FromAbstract;
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var schema = Schema(run);
        Assert.Equal("false", schema.FindType("middle")!.FindField("middleOnly")!.Manifest.Default!.ToJsonString());
        Assert.Equal("true", schema.FindType("middle")!.FindField("fromAbstract")!.Manifest.Default!.ToJsonString());
        Assert.Equal(["name", "middleOnly", "fromAbstract", "extra"], schema.FindType("middle")!.Fields.Select(f => f.Key));
        Assert.Equal("true", schema.FindType("final")!.FindField("fromAbstract")!.Manifest.Default!.ToJsonString());
        Assert.Equal("False:True:True", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void An_override_without_an_initializer_cant_keep_an_inherited_Default_that_contradicts_it()
    {
        var contradicted = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Default(true)] public virtual bool On { get; init; } = true;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override bool On { get; init; }
            }
            """);
        var diagnostic = Assert.Single(contradicted.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("without an initializer", diagnostic.GetMessage(), StringComparison.Ordinal);

        var repeated = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Default(true)] public virtual bool On { get; init; } = true;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Default(false)] public override bool On { get; init; }
            }
            """);
        Assert.Empty(repeated.GeneratorDiagnostics);
        Assert.Equal("false", Schema(repeated).FindType("thing")!.FindField("on")!.Manifest.Default!.ToJsonString());
    }

    [Fact]
    public void An_overridden_computed_property_and_base_computed_properties_stay_as_on_main()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Computed] public virtual int Length => 1;
                [Computed] public virtual int Count => 1;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override int Length => 2;
                public new int Count => 3;
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var thing = Schema(run).FindType("thing")!;
        Assert.Empty(thing.Computed);
    }

    [Fact]
    public void An_override_adds_RenamedFrom_to_its_bases()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [RenamedFrom("old1"), RenamedFrom("old2")] public virtual string? Label { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [RenamedFrom("old3")] public override string? Label { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var label = Schema(run).FindType("thing")!.FindField("label")!.Manifest;
        Assert.Equal(["old1", "old2", "old3"], label.RenamedFrom);
    }

    [Fact]
    public void Inherited_attributes_follow_every_override_level_and_a_new_declaration_starts_its_own_chain()
    {
        var declarations = """
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Visibility("members"), MaxLength(80), Filterable, RenamedFrom("old1")]
                public virtual string? Label { get; init; }
            }
            public abstract record MiddleThing : BaseThing
            {
                [MaxLength(40), RenamedFrom("old2")] public override string? Label { get; init; }
            }
            [Entry("overridden")]
            public sealed record Overridden : MiddleThing, IEntry
            {
                public override string? Label { get; init; }
            }
            [Entry("redeclared")]
            public sealed record Redeclared : MiddleThing, IEntry
            {
                public new string? Label { get; init; }
            }
            """;
        var run = Run(declarations);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var warnings = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0050" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning).ToList();
        var warning = Assert.Single(warnings);
        Assert.Contains("Redeclared.Label", warning.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("MiddleThing.Label", warning.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("Visibility", warning.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("Overridden.Label", warning.GetMessage(), StringComparison.Ordinal);
        var source = Source(declarations);
        Assert.Equal(source[..source.IndexOf("public new string? Label", StringComparison.Ordinal)].Count(c => c == '\n'),
            warning.Location.GetLineSpan().StartLinePosition.Line);
        var schema = Schema(run);
        var overridden = schema.FindType("overridden")!.FindField("label")!.Manifest;
        Assert.Equal(["members"], overridden.Visibility);
        Assert.Equal(40, overridden.Constraints!.MaxLength);
        Assert.True(overridden.Filterable);
        Assert.Equal(["old1", "old2"], overridden.RenamedFrom);
        var redeclared = schema.FindType("redeclared")!.FindField("label")!.Manifest;
        Assert.Null(redeclared.Visibility);
        Assert.Null(redeclared.Constraints?.MaxLength);
        Assert.False(redeclared.Filterable);
        Assert.Null(redeclared.RenamedFrom);
    }

    [Fact]
    public void AllowComponents_replace_as_one_family_across_arities_and_RequiresPermission_replaces_by_family()
    {
        var run = Run("""
            public sealed class FirstPermission : IPermission;
            public sealed class SecondPermission : IPermission;
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [AllowComponents<A>] [RequiresPermission<FirstPermission>]
                public virtual Components<IComponent> Blocks { get; init; } = [];
            }
            public interface IBlock : IComponent;
            [Component("a")] public sealed partial record A : IBlock;
            [Component("b")] public sealed partial record B : IBlock;
            [Component("c")] public sealed partial record C : IBlock;
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [AllowComponents<B, C>] [RequiresPermission<SecondPermission>]
                public override Components<IComponent> Blocks { get; init; } = [];
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var blocks = Schema(run).FindType("thing")!.FindField("blocks")!.Manifest;
        Assert.Equal(["b", "c"], blocks.Components);
        Assert.Equal("SecondPermission", blocks.RequiresPermission);
    }

    [Fact]
    public void A_new_field_that_drops_a_base_rule_warns_and_repeating_it_does_not()
    {
        var dropped = Run("""
            public sealed class FirstPermission : IPermission;
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Visibility("members"), PersonalData, RequiresPermission<FirstPermission>]
                public virtual string? Contact { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public new string? Contact { get; init; }
            }
            """);
        var warnings = dropped.GeneratorDiagnostics.Where(d => d.Id == "ARN0050" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning).ToList();
        Assert.Equal(3, warnings.Count);
        Assert.Contains(warnings, w => w.GetMessage().Contains("Thing.Contact", StringComparison.Ordinal) && w.GetMessage().Contains("BaseThing", StringComparison.Ordinal) && w.GetMessage().Contains("Visibility", StringComparison.Ordinal) && w.GetMessage().Contains("ARN0050", StringComparison.Ordinal) && w.GetMessage().Contains("NoWarn", StringComparison.Ordinal) && !w.GetMessage().Contains("pragma", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.GetMessage().Contains("PersonalData", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.GetMessage().Contains("RequiresPermission", StringComparison.Ordinal));

        var repeated = Run("""
            public sealed class FirstPermission : IPermission;
            public sealed class SecondPermission : IPermission;
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Visibility("members"), PersonalData, RequiresPermission<FirstPermission>]
                public virtual string? Contact { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Visibility(Visibility.Nobody), PersonalData, RequiresPermission<SecondPermission>]
                public new string? Contact { get; init; }
            }
            """);
        Assert.DoesNotContain(repeated.GeneratorDiagnostics, d => d.Id == "ARN0050");
    }

    [Theory]
    [InlineData("public override bool On { get => true; }")]
    [InlineData("public override bool On => base.On;")]
    [InlineData("public new bool On => true;")]
    [InlineData("private new bool On { get; init; } = true;")]
    [InlineData("protected new bool On { get; init; } = true;")]
    [InlineData("internal new bool On { get; init; } = true;")]
    [InlineData("public static new bool On => true;")]
    public void A_non_field_derived_declaration_hiding_a_base_field_is_an_error(string member)
    {
        var run = Run($$"""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool On { get; init; } = false;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                {{member}}
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0051" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("Thing.On", error.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("BaseThing.On", error.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("a field must be a public property with a getter and an init or set accessor", error.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("aronia.schema.g.cs", run.HintNames);
    }

    [Fact]
    public void A_constructor_assignment_to_own_and_inherited_stored_fields_warns()
    {
        var run = Run("""
            public record HeldBase
            {
                public bool Inherited { get; init; } = false;
            }
            [Entry("leaf")]
            public sealed record LeafRecord : HeldBase, IEntry
            {
                [Title] public string? Name { get; init; }
                public bool Own { get; init; } = false;
                public LeafRecord()
                {
                    Own = true;
                    Inherited = true;
                }
            }
            """);
        var warnings = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0052" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.GetMessage().Contains("LeafRecord", StringComparison.Ordinal) && w.GetMessage().Contains("LeafRecord.Own", StringComparison.Ordinal) && w.GetMessage().Contains("NoWarn", StringComparison.Ordinal) && !w.GetMessage().Contains("pragma", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.GetMessage().Contains("LeafRecord", StringComparison.Ordinal) && w.GetMessage().Contains("HeldBase.Inherited", StringComparison.Ordinal));
    }

    [Fact]
    public void A_base_record_constructor_in_the_same_compilation_assigning_a_stored_field_warns()
    {
        var run = Run("""
            public record BaseThing
            {
                public bool On { get; init; } = false;
                public BaseThing()
                {
                    On = true;
                }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning);
        Assert.Contains("BaseThing", warning.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("On", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void Primary_constructor_stored_fields_and_base_arguments_that_differ_from_the_manifest_warn()
    {
        var run = Run("""
            public record BaseThing(bool On, string? Note);
            [Entry("thing")]
            public sealed record Thing() : BaseThing(true, "own"), IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """);
        var warnings = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0052" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.GetMessage().Contains("On", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.GetMessage().Contains("Note", StringComparison.Ordinal));
    }

    [Fact]
    public void Constructors_that_do_not_change_a_stored_fields_default_do_not_warn()
    {
        var run = Run("""
            public record BaseThing
            {
                public bool On { get; init; } = false;
            }
            [Entry("same")]
            public sealed record Same : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                public Same()
                {
                    On = false;
                }
            }
            [Entry("copy")]
            public sealed record Copy : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                public Copy()
                {
                }
                protected Copy(Copy original) : base(original)
                {
                    On = original.On;
                }
            }
            [Entry("helper")]
            public sealed record Helper : BaseThing, IEntry
            {
                private bool _on;
                public bool OnHelper => _on;
                [Title] public string? Name { get; init; }
                public Helper()
                {
                    _on = true;
                }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void An_object_initializer_or_with_expression_in_a_constructor_does_not_warn()
    {
        var run = Run("""
            public record BaseThing
            {
                public bool On { get; init; } = false;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                public Thing()
                {
                    var other = new BaseThing { On = true };
                    var copy = other with { On = true };
                }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void Compound_coalescing_deconstructing_and_increment_assignments_warn()
    {
        var run = Run("""
            public record BaseThing
            {
                public bool On { get; set; } = false;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                public bool Off { get; set; } = false;
                public int Incremented { get; set; }
                public int Decremented { get; set; }
                public string? Note { get; set; }
                public Thing()
                {
                    Incremented++;
                    Decremented--;
                    On |= true;
                    Note ??= "x";
                    (Off, Incremented) = (true, 5);
                }
            }
            """);
        var warnings = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0052" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning).ToList();
        foreach (var field in new[] { "Incremented", "Decremented", "On", "Note", "Off" })
        {
            Assert.Contains(warnings, w => w.GetMessage().Contains(field, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Constants_equal_to_the_manifest_default_in_a_constructor_do_not_warn()
    {
        var run = Run("""
            public enum Mood { Calm = 0, Loud = 1 }
            public record BaseThing
            {
                public string Text { get; init; } = "";
                public string? Nullable { get; init; }
                public int Count { get; init; }
                public Mood Tone { get; init; } = Mood.Calm;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                public string Empty { get; init; } = string.Empty;
                public Thing()
                {
                    Empty = string.Empty;
                    Text = string.Empty;
                    Nullable = null;
                    Count = default;
                    Tone = Mood.Calm;
                }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void A_generic_base_record_constructor_in_the_same_compilation_warns()
    {
        var run = Run("""
            public record BaseThing<T>
            {
                public bool On { get; init; } = false;
                public BaseThing()
                {
                    On = true;
                }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing<string>, IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning);
        Assert.Contains("BaseThing", warning.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("On", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_omitted_optional_base_parameter_uses_its_default_and_warns_only_when_it_differs()
    {
        var matches = Run("""
            public record BaseThing(bool On = false, string? Note = null);
            [Entry("thing")]
            public sealed record Thing() : BaseThing(), IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """);
        Assert.DoesNotContain(matches.GeneratorDiagnostics, d => d.Id == "ARN0052");

        var differs = Run("""
            public record BaseThing(bool On = true);
            [Entry("thing")]
            public sealed record Thing() : BaseThing(), IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """);
        var warning = Assert.Single(differs.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("On", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void Compound_and_deconstruction_assignments_that_keep_the_default_do_not_warn()
    {
        var run = Run("""
            public record BaseThing
            {
                public bool On { get; set; } = false;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                public int Count { get; set; }
                public string? Note { get; set; }
                public bool Off { get; set; } = false;
                public Thing()
                {
                    Count += 0;
                    On |= false;
                    Note ??= null;
                    (Off, Count) = (false, 0);
                }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void A_primary_constructor_positional_field_passed_a_nondefault_value_warns()
    {
        var run = Run("""
            [Entry("thing")]
            public sealed record Thing(bool On) : IEntry
            {
                [Title] public string? Name { get; init; }
                public Thing() : this(true)
                {
                }
            }
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("On", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_this_constructor_chain_resolves_a_constant_base_argument_against_the_manifest_default()
    {
        var run = Run("""
            public record BaseThing(bool On);
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                public Thing() : this(false)
                {
                }
                private Thing(bool on) : base(on)
                {
                }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void A_base_constructor_chain_resolves_a_constant_parameter_against_the_manifest_default()
    {
        var run = Run("""
            public record BaseThing(bool On);
            public record MiddleThing(bool Value) : BaseThing(Value);
            [Entry("thing")]
            public sealed record Thing() : MiddleThing(false), IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void Assignments_in_lambdas_local_functions_and_called_methods_do_not_warn()
    {
        var run = Run("""
            public record BaseThing
            {
                public bool On { get; set; } = false;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                public Thing()
                {
                    void Local() { On = true; }
                    System.Action lambda = () => On = true;
                    Helper();
                }
                private void Helper()
                {
                    On = true;
                }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void A_plain_object_used_by_two_content_types_reports_its_constructor_warning_once()
    {
        var run = Run("""
            public sealed record Meta
            {
                public bool On { get; init; } = false;
                public Meta()
                {
                    On = true;
                }
            }
            [Entry("one")]
            public sealed record One : IEntry
            {
                [Title] public string? Name { get; init; }
                public Meta Meta { get; init; } = new();
            }
            [Entry("two")]
            public sealed record Two : IEntry
            {
                [Title] public string? Name { get; init; }
                public Meta Meta { get; init; } = new();
            }
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("Meta", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_base_record_constructor_seen_for_two_content_types_reports_once()
    {
        var run = Run("""
            public record BaseThing
            {
                public bool On { get; init; } = false;
                public BaseThing()
                {
                    On = true;
                }
            }
            [Entry("one")]
            public sealed record One : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
            }
            [Entry("two")]
            public sealed record Two : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("BaseThing", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_getter_returning_the_base_field_takes_the_bases_default_for_override_and_new()
    {
        var run = Run("""
            public enum Mood { Calm = 0, Happy = 1 }
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool Flag { get; init; } = true;
                public virtual int Count { get; init; } = 7;
                public virtual decimal Price { get; init; } = 1.5m;
                public virtual Mood Tone { get; init; } = Mood.Happy;
                public virtual string Label { get; init; } = "base";
                public virtual IReadOnlyList<string> Tags { get; init; } = ["a", "b"];
            }
            [Entry("overridden")]
            public sealed record Overridden : BaseThing, IEntry
            {
                public override bool Flag { get => base.Flag; init => base.Flag = value; }
                public override int Count { get => base.Count; init => base.Count = value; }
                public override decimal Price { get => base.Price; init => base.Price = value; }
                public override Mood Tone { get => base.Tone; init => base.Tone = value; }
                public override string Label { get => base.Label; init => base.Label = value; }
                public override IReadOnlyList<string> Tags { get => base.Tags; init => base.Tags = value; }
            }
            [Entry("redeclared")]
            public sealed record Redeclared : BaseThing, IEntry
            {
                public new bool Flag { get => base.Flag; init => base.Flag = value; }
                public new int Count { get => base.Count; init => base.Count = value; }
                public new decimal Price { get => base.Price; init => base.Price = value; }
                public new Mood Tone { get => base.Tone; init => base.Tone = value; }
                public new string Label { get => base.Label; init => base.Label = value; }
                public new IReadOnlyList<string> Tags { get => base.Tags; init => base.Tags = value; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var o = new Overridden { Name = "o" };
                    var n = new Redeclared { Name = "n" };
                    return string.Join("|",
                        o.Flag, o.Count, o.Price.ToString(System.Globalization.CultureInfo.InvariantCulture), o.Tone, o.Label, string.Join(",", o.Tags),
                        n.Flag, n.Count, n.Price.ToString(System.Globalization.CultureInfo.InvariantCulture), n.Tone, n.Label, string.Join(",", n.Tags));
                }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var schema = Schema(run);
        foreach (var key in new[] { "overridden", "redeclared" })
        {
            var type = schema.FindType(key)!;
            Assert.Equal("true", type.FindField("flag")!.Manifest.Default!.ToJsonString());
            Assert.Equal("7", type.FindField("count")!.Manifest.Default!.ToJsonString());
            Assert.Equal("\"1.5\"", type.FindField("price")!.Manifest.Default!.ToJsonString());
            Assert.Equal("\"happy\"", type.FindField("tone")!.Manifest.Default!.ToJsonString());
            Assert.Equal("\"base\"", type.FindField("label")!.Manifest.Default!.ToJsonString());
            Assert.Equal("[\"a\",\"b\"]", type.FindField("tags")!.Manifest.Default!.ToJsonString());
        }
        Assert.Equal("True|7|1.5|Happy|base|a,b|True|7|1.5|Happy|base|a,b", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_redeclared_field_with_any_other_getter_needs_a_Default()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual int Count { get; init; } = 7;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override int Count { get => base.Count + 1; init => base.Count = value; }
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("Count", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("[Default", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("give it a constant initializer", diagnostic.GetMessage(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Default_on_a_base_returning_getter_must_match_the_bases_default()
    {
        var accepted = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Default(5)] public virtual int Count { get; init; } = 5;
            }
            [Entry("overridden")]
            public sealed record Overridden : BaseThing, IEntry
            {
                [Default(5)] public override int Count { get => base.Count; init => base.Count = value; }
            }
            """);
        Assert.Empty(accepted.GeneratorDiagnostics);
        Assert.Equal("5", Schema(accepted).FindType("overridden")!.FindField("count")!.Manifest.Default!.ToJsonString());

        var mismatched = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual int Other { get; init; } = 6;
            }
            [Entry("redeclared")]
            public sealed record Redeclared : BaseThing, IEntry
            {
                [Default(10)] public new int Other { get => base.Other; init => base.Other = value; }
            }
            """);
        var diagnostic = Assert.Single(mismatched.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("Other", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("base field", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_field_keyword_backing_field_getter_keeps_the_csharp_default()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool Flag { get; init; } = true;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override bool Flag { get => field; init => field = value; }
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.Flag.ToString();
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("false", Schema(run).FindType("thing")!.FindField("flag")!.Manifest.Default!.ToJsonString());
        Assert.Equal("False", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_field_keyword_getter_that_is_not_just_the_backing_field_needs_a_Default()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool Flag { get; init; } = true;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override bool Flag { get => field || true; init => field = value; }
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("Flag", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_partial_type_chooses_its_constructor_once_not_once_per_declaration()
    {
        var run = Run("""
            public record BaseThing
            {
                public int Number { get; init; } = 1;
                public BaseThing()
                {
                    Number = 2;
                }
                public BaseThing(int number)
                {
                    Number = number;
                }
            }
            [Entry("thing")]
            public sealed partial record Thing : BaseThing, IEntry
            {
                public Thing() : base(1)
                {
                }
            }
            public sealed partial record Thing
            {
                [Title] public string? Name { get; init; }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void A_static_constructor_is_not_the_parameterless_constructor()
    {
        var run = Run("""
            public record BaseThing
            {
                public int Number { get; init; } = 1;
                public BaseThing()
                {
                    Number = 2;
                }
                public BaseThing(int number)
                {
                    Number = number;
                }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                static Thing()
                {
                }
                public Thing() : base(1)
                {
                }
                [Title] public string? Name { get; init; }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void List_and_object_constructor_assignments_equal_to_their_defaults_do_not_warn()
    {
        var run = Run("""
            public sealed record Meta
            {
                public bool On { get; init; } = false;
            }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public string? Name { get; init; }
                public IReadOnlyList<string> Tags { get; init; } = [];
                public IReadOnlyList<string> Tags2 { get; init; } = ["a"];
                public IReadOnlyList<string> Changed { get; init; } = ["a"];
                public Meta Obj { get; init; } = new();
                public Thing()
                {
                    Tags = [];
                    Tags2 = ["a"];
                    Changed = ["b"];
                    Obj = new();
                }
            }
            """);
        var warnings = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0052").ToList();
        var warning = Assert.Single(warnings);
        Assert.Contains("Changed", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_required_field_assigned_in_a_SetsRequiredMembers_constructor_does_not_warn()
    {
        var run = Run("""
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
                public Thing()
                {
                    Name = "x";
                }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
    }

    [Fact]
    public void An_implicit_base_call_follows_a_constructor_with_only_optional_parameters()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                public bool On { get; init; } = false;
                public BaseThing(bool on = true)
                {
                    On = on;
                }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("On", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_chain_of_implicit_constructors_checks_the_base_constructor_it_calls()
    {
        var run = Run("""
            public abstract record Above
            {
                [Title] public string? Name { get; init; }
                public string X { get; init; } = "y";
                protected Above() { X = "z"; }
            }
            public abstract record Middle : Above;
            public abstract record Between : Middle;
            [Entry("thing")] public sealed record Thing : Between, IEntry;
            public abstract record QuietAbove
            {
                public string X { get; init; } = "y";
                protected QuietAbove() { X = "y"; }
            }
            public abstract record QuietMiddle : QuietAbove;
            [Entry("quiet")] public sealed record Quiet : QuietMiddle, IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("Above", warning.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("X", warning.GetMessage(), StringComparison.Ordinal);
        Assert.Equal("\"y\"", Schema(run).FindType("thing")!.FindField("x")!.Manifest.Default!.ToJsonString());
        Assert.Equal("\"y\"", Schema(run).FindType("quiet")!.FindField("x")!.Manifest.Default!.ToJsonString());
    }

    [Fact]
    public void A_chain_through_a_positional_record_follows_its_base_arguments()
    {
        var run = Run("""
            public abstract record Above
            {
                [Title] public string? Name { get; init; }
                public string X { get; init; } = "y";
                protected Above(bool value) { X = value ? "z" : "w"; }
            }
            public abstract record Middle(bool Value = false) : Above(Value);
            public abstract record Between : Middle;
            [Entry("thing")] public sealed record Thing : Between, IEntry;
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("X", warning.GetMessage(), StringComparison.Ordinal);
        Assert.Equal("\"y\"", Schema(run).FindType("thing")!.FindField("x")!.Manifest.Default!.ToJsonString());
    }

    [Fact]
    public void A_chain_through_a_primary_constructor_follows_its_base_arguments()
    {
        var run = Run("""
            public abstract class Above
            {
                [Title] public string? Name { get; init; }
                public string X { get; init; } = "y";
                protected Above(string value) { X = value; }
            }
            public abstract class Middle(string value = "z") : Above(value);
            public abstract class Between : Middle;
            [Entry("thing")] public sealed class Thing : Between, IEntry;
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("X", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_base_constructor_in_another_assembly_is_not_followed_and_does_not_crash()
    {
        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.External", """
            using Aronia;
            namespace Sample.External;
            public abstract record ExternalBase
            {
                [Default("y")] public string X { get; init; } = "y";
                protected ExternalBase() { X = "z"; }
            }
            """);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [compiled.Reference], Source("""
            public abstract record Above
            {
                public string X { get; init; } = "y";
                protected Above() { X = "z"; }
            }
            public abstract record Middle : Above;
            [Entry("local")] public sealed record Local : Middle, IEntry
            {
                [Title] public string? Name { get; init; }
            }
            public abstract record ExternalMiddle : Sample.External.ExternalBase;
            [Entry("external")] public sealed record ExternalThing : ExternalMiddle, IEntry
            {
                [Title] public string? Name { get; init; }
            }
            """));
        Assert.Empty(run.CompileErrors);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("X", warning.GetMessage(), StringComparison.Ordinal);
        Assert.Equal("\"y\"", Schema(run).FindType("external")!.FindField("x")!.Manifest.Default!.ToJsonString());
    }

    [Fact]
    public void A_record_copy_constructor_is_not_followed()
    {
        var run = Run("""
            public abstract record Above
            {
                [Title] public string? Name { get; init; }
                public string X { get; init; } = "y";
                public string Y { get; init; } = "y";
                protected Above() { X = "z"; }
                protected Above(Above original) { Y = original.Y; }
            }
            public abstract record Middle : Above;
            [Entry("thing")] public sealed record Thing : Middle, IEntry;
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("X", warning.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("Y", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("int value = 1")]
    [InlineData("params string[] values")]
    public void An_implicit_chain_follows_a_base_constructor_with_omitted_optional_or_params_arguments(string parameters)
    {
        var run = Run($$"""
            public abstract record Above
            {
                [Title] public string? Name { get; init; }
                public string X { get; init; } = "y";
                protected Above({{parameters}}) { X = "z"; }
            }
            public abstract record Middle : Above;
            [Entry("thing")] public sealed record Thing : Middle, IEntry;
            """);
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("X", warning.GetMessage(), StringComparison.Ordinal);
    }

    public static IEnumerable<object[]> NonPositionalPrimaryConstructorCases()
    {
        const string Above = """
            public abstract class Above(string X = "z")
            {
                [Title] public string? Name { get; init; }
                public string X { get; init; } = "y";
                public string Q() => X;
            }
            """;
        yield return ["direct", Above + """
            [Entry("thing")] public sealed class Thing : Above, IEntry;
            """];
        yield return ["through middle", Above + """
            public abstract class Middle : Above;
            [Entry("thing")] public sealed class Thing : Middle, IEntry;
            """];
        yield return ["through middle with base argument", Above + """
            public abstract class Middle : Above
            {
                protected Middle() : base("log") { }
            }
            [Entry("thing")] public sealed class Thing : Middle, IEntry;
            """];
        yield return ["direct with base argument", Above + """
            [Entry("thing")] public sealed class Thing : Above, IEntry
            {
                public Thing() : base("log") { }
            }
            """];
        yield return ["this constructor chain", Above + """
            [Entry("thing")] public sealed class Thing : Above, IEntry
            {
                public Thing() : this("b") { }
                private Thing(string value) : base(value) { }
            }
            """];
        yield return ["record with an explicit property of the same name", """
            public abstract record Above(string X = "z")
            {
                [Title] public string? Name { get; init; }
                public string X { get; init; } = "y";
                public string Q() => X;
            }
            public abstract record Middle : Above;
            [Entry("thing")] public sealed record Thing : Middle, IEntry;
            """];
    }

    [Theory]
    [MemberData(nameof(NonPositionalPrimaryConstructorCases))]
    public void A_primary_constructor_parameter_that_is_not_a_positional_property_does_not_warn(string label, string declarations)
    {
        var run = Run(declarations + """

            public static class Probe
            {
                public static string Run() => new Thing().X;
            }
            """);
        Assert.True(run.GeneratorDiagnostics.Count == 0, $"{label}: {string.Join("; ", run.GeneratorDiagnostics)}");
        Assert.Equal("\"y\"", Schema(run).FindType("thing")!.FindField("x")!.Manifest.Default!.ToJsonString());
        Assert.Equal("y", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Theory]
    [InlineData("record", "public sealed record Thing() : Above(\"z\"), IEntry;")]
    [InlineData("record", "public sealed record Thing : Middle, IEntry; public abstract record Middle() : Above(\"z\");")]
    [InlineData("class", "public sealed class Thing() : Above(\"z\"), IEntry;")]
    public void A_property_initialised_with_the_primary_constructor_parameter_takes_the_argument(string kind, string thing)
    {
        var run = Run($$"""
            public abstract {{kind}} Above(string? X)
            {
                [Title] public string? Name { get; init; }
                public string? X { get; init; } = X;
            }
            [Entry("thing")] {{thing}}
            public static class Probe
            {
                public static string Run() => new Thing().X!;
            }
            """);
        Assert.Equal("z", RunProbe(run, "Sample.Model.Probe", "Run"));
        var warning = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("X", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""protected Above(params string[] v) { } protected Above(int v = 1) { X = "z"; }""", "z", true)]
    [InlineData("""protected Above(params string[] v) { X = "z"; } protected Above(int v = 1) { }""", "y", false)]
    [InlineData("""private Above() { X = "z"; } protected Above(int v = 1) { }""", "y", false)]
    [InlineData("""private Above() { } protected Above(int v = 1) { X = "z"; }""", "z", true)]
    [InlineData("""internal Above() { X = "z"; } protected Above(int v = 1) { }""", "z", true)]
    [InlineData("""private protected Above() { X = "z"; } protected Above(int v = 1) { }""", "z", true)]
    [InlineData("""protected Above(params object[] v) { X = "z"; } protected Above(params string[] v) { }""", "y", false)]
    [InlineData("""protected Above(params object[] v) { } protected Above(params string[] v) { X = "z"; }""", "z", false)]
    public void A_compiler_made_constructor_uses_the_accessible_base_overload_C_sharp_calls(string constructors, string instance, bool warns)
    {
        var run = Run($$"""
            public abstract class Above
            {
                public string X { get; init; } = "y";
                {{constructors}}
            }
            public abstract class Middle : Above;
            [Entry("thing")] public sealed class Thing : Middle, IEntry
            {
                [Title] public string? Name { get; init; }
            }
            public static class Probe
            {
                public static string Run() => new Thing().X;
            }
            """);
        Assert.Equal(instance, RunProbe(run, "Sample.Model.Probe", "Run"));
        Assert.Equal(warns ? ["ARN0052"] : [], run.GeneratorDiagnostics.Select(d => d.Id));
        Assert.Equal("\"y\"", Schema(run).FindType("thing")!.FindField("x")!.Manifest.Default!.ToJsonString());
    }

    [Theory]
    [InlineData("""public Thing() : base() { }""", """protected Above(params string[] v) { } protected Above(int v = 1) { X = "z"; }""", true)]
    [InlineData("""public Thing() : base() { }""", """protected Above(params string[] v) { X = "z"; } protected Above(int v = 1) { }""", false)]
    [InlineData("""public Thing() : base("log") { }""", """protected Above(params string[] v) { X = "z"; } protected Above(int v = 1) { }""", true)]
    [InlineData("""public Thing() : base("log") { }""", """protected Above(params string[] v) { } protected Above(int v = 1) { X = "z"; }""", false)]
    public void An_explicit_base_call_keeps_its_chosen_overload(string constructor, string constructors, bool warns)
    {
        var run = Run($$"""
            public abstract class Above
            {
                public string X { get; init; } = "y";
                {{constructors}}
            }
            [Entry("thing")] public sealed class Thing : Above, IEntry
            {
                [Title] public string? Name { get; init; }
                {{constructor}}
            }
            """);
        Assert.Equal(warns ? ["ARN0052"] : [], run.GeneratorDiagnostics.Select(d => d.Id));
    }

    [Fact]
    public void A_base_returning_getter_reports_the_bases_Default_mismatch_for_override_and_new()
    {
        foreach (var keyword in new[] { "override", "new" })
        {
            var run = Run($$"""
                public abstract record BaseThing
                {
                    [Title] public string? Name { get; init; }
                    [Default(5)] public virtual int N { get; init; } = 6;
                }
                [Entry("thing")]
                public sealed record Thing : BaseThing, IEntry
                {
                    public {{keyword}} int N { get => base.N; init => base.N = value; }
                }
                """);
            var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
            Assert.Contains("N", diagnostic.GetMessage(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Negating_the_base_field_in_an_override_needs_its_own_Default()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Default(true)] public virtual bool On { get; init; } = true;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override bool On { get => !base.On; init => base.On = value; }
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("On", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("[Default", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_leaf_base_returning_getter_checks_the_middle_overrides_inherited_Default_and_initializer()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                [Default(true)] public virtual bool On { get; init; } = true;
            }
            public abstract record MiddleThing : BaseThing
            {
                public override bool On { get; init; } = false;
            }
            [Entry("leaf")]
            public sealed record Leaf : MiddleThing, IEntry
            {
                public override bool On { get => base.On; init => base.On = value; }
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("On", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("initializer", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_field_getter_that_reads_its_backing_field_needs_a_Default_and_accepts_its_own()
    {
        var missing = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual string Label { get; init; } = "base";
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override string Label { get => field.Length == 0 ? "Untitled" : field; init; } = "";
            }
            """);
        var diagnostic = Assert.Single(missing.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("Label", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("[Default", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("compile", diagnostic.GetMessage(), StringComparison.OrdinalIgnoreCase);

        var accepted = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual string Label { get; init; } = "base";
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Default("Untitled")] public override string Label { get => field.Length == 0 ? "Untitled" : field; init; } = "";
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.Label;
            }
            """);
        Assert.Empty(accepted.GeneratorDiagnostics);
        Assert.Empty(accepted.CompileErrors);
        Assert.Equal("\"Untitled\"", Schema(accepted).FindType("thing")!.FindField("label")!.Manifest.Default!.ToJsonString());
        Assert.Equal("Untitled", RunProbe(accepted, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_negated_field_getter_needs_a_Default_and_takes_it_unchecked()
    {
        var missing = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool Flag { get; init; } = true;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override bool Flag { get => !field; init; } = true;
            }
            """);
        var diagnostic = Assert.Single(missing.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("Flag", diagnostic.GetMessage(), StringComparison.Ordinal);

        var accepted = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool Flag { get; init; } = true;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Default(false)] public override bool Flag { get => !field; init; } = true;
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.Flag.ToString();
            }
            """);
        Assert.Empty(accepted.GeneratorDiagnostics);
        Assert.Empty(accepted.CompileErrors);
        Assert.Equal("false", Schema(accepted).FindType("thing")!.FindField("flag")!.Manifest.Default!.ToJsonString());
        Assert.Equal("False", RunProbe(accepted, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_base_returning_getter_ignores_an_initializer_on_a_field_backing_setter()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool On { get; init; } = false;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override bool On { get => base.On; init => field = value; } = true;
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.On.ToString();
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("false", Schema(run).FindType("thing")!.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("False", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_custom_getter_on_a_plain_object_or_refs_field_keeps_the_bases_default()
    {
        var run = Run("""
            public sealed record Meta
            {
                public bool On { get; init; } = false;
            }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public string? Name { get; init; }
            }
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual Meta Obj { get; init; } = new();
                public virtual Refs<Thing> R { get; init; } = [];
            }
            [Entry("leaf")]
            public sealed record Leaf : BaseThing, IEntry
            {
                public override Meta Obj { get => base.Obj ?? new(); init => base.Obj = value; }
                public override Refs<Thing> R { get => base.R; init => base.R = value; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var leaf = new Leaf { Name = "x" };
                    return leaf.Obj.On + ":" + leaf.R.Count;
                }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var leaf = Schema(run).FindType("leaf")!;
        Assert.Equal("{\"on\":false}", leaf.FindField("obj")!.Manifest.Default!.ToJsonString());
        Assert.Equal("[]", leaf.FindField("r")!.Manifest.Default!.ToJsonString());
        Assert.Equal("False:0", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void Redeclared_field_defaults_follow_the_getter_table_for_every_scalar_and_list_type()
    {
        var run = Run("""
            public enum Mood { Calm = 0, Happy = 1 }
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool Flag { get; init; } = true;
                public virtual int Count { get; init; } = 7;
                public virtual decimal Price { get; init; } = 1.5m;
                public virtual Mood Tone { get; init; } = Mood.Happy;
                public virtual string Label { get; init; } = "base";
                public virtual IReadOnlyList<string> Tags { get; init; } = ["a", "b"];
            }
            [Entry("backing")]
            public sealed record Backing : BaseThing, IEntry
            {
                public override bool Flag { get; init; } = false;
                public override int Count { get; init; } = 8;
                public override decimal Price { get; init; } = 2.5m;
                public override Mood Tone { get; init; } = Mood.Calm;
                public override string Label { get; init; } = "own";
                public override IReadOnlyList<string> Tags { get; init; } = ["x"];
            }
            [Entry("defaults")]
            public sealed record Defaults : BaseThing, IEntry
            {
                public override bool Flag { get; init; }
                public override int Count { get; init; }
                public override decimal Price { get; init; }
                public override Mood Tone { get; init; }
            }
            [Entry("base")]
            public sealed record BaseReturning : BaseThing, IEntry
            {
                public override bool Flag { get => base.Flag; init => base.Flag = value; }
                public override int Count { get => base.Count; init => base.Count = value; }
                public override decimal Price { get => base.Price; init => base.Price = value; }
                public override Mood Tone { get => base.Tone; init => base.Tone = value; }
                public override string Label { get => base.Label; init => base.Label = value; }
                public override IReadOnlyList<string> Tags { get => base.Tags; init => base.Tags = value; }
            }
            [Entry("own")]
            public sealed record Own : BaseThing, IEntry
            {
                [Default(false)] public override bool Flag { get => !base.Flag; init => base.Flag = value; }
                [Default(8)] public override int Count { get => base.Count + 1; init => base.Count = value; }
                [Default("2.5")] public override decimal Price { get => base.Price + 1m; init => base.Price = value; }
                [Default(Mood.Calm)] public override Mood Tone { get => base.Tone == Mood.Happy ? Mood.Calm : Mood.Happy; init => base.Tone = value; }
                [Default("own")] public override string Label { get => base.Label == "base" ? "own" : "base"; init => base.Label = value; }
                [Default("x", "y")] public override IReadOnlyList<string> Tags { get => new[] { "x", "y" }; init => base.Tags = value; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var b = new Backing { Name = "b" };
                    var d = new Defaults { Name = "d" };
                    var r = new BaseReturning { Name = "r" };
                    var o = new Own { Name = "o" };
                    return string.Join("|",
                        b.Flag, b.Count, b.Price.ToString(System.Globalization.CultureInfo.InvariantCulture), b.Tone, b.Label, string.Join(",", b.Tags),
                        d.Flag, d.Count, d.Price.ToString(System.Globalization.CultureInfo.InvariantCulture), d.Tone,
                        r.Flag, r.Count, r.Price.ToString(System.Globalization.CultureInfo.InvariantCulture), r.Tone, r.Label, string.Join(",", r.Tags),
                        o.Flag, o.Count, o.Price.ToString(System.Globalization.CultureInfo.InvariantCulture), o.Tone, o.Label, string.Join(",", o.Tags));
                }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var schema = Schema(run);
        void AssertDefaults(string key, string flag, string count, string price, string tone, string? label, string? tags)
        {
            var type = schema.FindType(key)!;
            Assert.Equal(flag, type.FindField("flag")!.Manifest.Default!.ToJsonString());
            Assert.Equal(count, type.FindField("count")!.Manifest.Default!.ToJsonString());
            Assert.Equal(price, type.FindField("price")!.Manifest.Default!.ToJsonString());
            Assert.Equal(tone, type.FindField("tone")!.Manifest.Default!.ToJsonString());
            if (label is not null) Assert.Equal(label, type.FindField("label")!.Manifest.Default!.ToJsonString());
            if (tags is not null) Assert.Equal(tags, type.FindField("tags")!.Manifest.Default!.ToJsonString());
        }
        AssertDefaults("backing", "false", "8", "\"2.5\"", "\"calm\"", "\"own\"", "[\"x\"]");
        AssertDefaults("defaults", "false", "0", "\"0\"", "\"calm\"", null, null);
        AssertDefaults("base", "true", "7", "\"1.5\"", "\"happy\"", "\"base\"", "[\"a\",\"b\"]");
        AssertDefaults("own", "false", "8", "\"2.5\"", "\"calm\"", "\"own\"", "[\"x\",\"y\"]");
        Assert.Equal("False|8|2.5|Calm|own|x|False|0|0|Calm|True|7|1.5|Happy|base|a,b|False|8|2.5|Calm|own|x,y",
            RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void Empty_list_expressions_and_an_empty_list_base_argument_do_not_warn()
    {
        var run = Run("""
            public record BaseThing
            {
                public IReadOnlyList<string> Tags { get; init; } = [];
                public BaseThing(IReadOnlyList<string> tags)
                {
                    Tags = tags;
                }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public string? Name { get; init; }
                public IReadOnlyList<string> FromArray { get; init; } = [];
                public IReadOnlyList<string> FromEnumerable { get; init; } = [];
                public IReadOnlyList<string> FromList { get; init; } = [];
                public Thing() : base([])
                {
                    Tags = [];
                    FromArray = Array.Empty<string>();
                    FromEnumerable = Enumerable.Empty<string>().ToArray();
                    FromList = new List<string>();
                }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Empty(run.CompileErrors);
    }

    [Theory]
    [InlineData("emitted")]
    [InlineData("reference")]
    [InlineData("compilation")]
    public void A_library_base_without_source_records_its_inherited_Default_or_what_main_records_without_a_message(string kind)
    {
        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.Library", """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Library;
            public abstract record A
            {
                public virtual bool On { get; init; } = true;
                [Default(true)] public virtual bool Flag { get; init; } = true;
                public virtual IReadOnlyList<string> L { get; init; } = [];
            }
            public abstract record B : A
            {
                public override bool On { get; init; }
                public override bool Flag { get; init; } = true;
                public override IReadOnlyList<string> L { get; init; } = [];
            }
            """);
        var reference = kind switch
        {
            "emitted" => compiled.Reference,
            "reference" => compiled.ReferenceAssemblyReference,
            _ => compiled.CompilationReference,
        };
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], Source("""
            [Entry("thing")]
            public sealed record Thing : Sample.Library.B, IEntry
            {
                [Title] public required string Name { get; init; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var thing = new Thing { Name = "x" };
                    return thing.On + "|" + thing.Flag + "|" + string.Join(",", thing.L);
                }
            }
            """));
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var thing = Schema(run).FindType("thing")!;
        Assert.Equal("false", thing.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("true", thing.FindField("flag")!.Manifest.Default!.ToJsonString());
        Assert.Equal("[]", thing.FindField("l")!.Manifest.Default!.ToJsonString());
        Assert.Equal("False|True|", RunProbe(run, "Sample.Model.Probe", "Run", ("Sample.Library", compiled.Image)));
    }

    [Fact]
    public void A_library_generic_base_without_source_records_its_inherited_Default_without_a_message()
    {
        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.Generic.Library", """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Generic.Library;
            public abstract record A<T>
            {
                [Default(true)] public virtual bool On { get; init; } = true;
                public virtual IReadOnlyList<string> L { get; init; } = [];
            }
            public abstract record B<T> : A<T>
            {
                public override bool On { get; init; } = true;
                public override IReadOnlyList<string> L { get; init; } = [];
            }
            """);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [compiled.Reference], Source("""
            [Entry("thing")]
            public sealed record Thing : Sample.Generic.Library.B<int>, IEntry
            {
                [Title] public required string Name { get; init; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var thing = new Thing { Name = "x" };
                    return thing.On + "|" + string.Join(",", thing.L);
                }
            }
            """));
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var thing = Schema(run).FindType("thing")!;
        Assert.Equal("true", thing.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("[]", thing.FindField("l")!.Manifest.Default!.ToJsonString());
        Assert.Equal("True|", RunProbe(run, "Sample.Model.Probe", "Run", ("Sample.Generic.Library", compiled.Image)));
    }

    [Fact]
    public void A_positional_parameter_that_overrides_a_base_field_is_a_backing_field()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                public abstract bool On { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing(bool On) : BaseThing, IEntry
            {
                [Title] public required string Name { get; init; }
                public Thing() : this(false)
                {
                }
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.On.ToString();
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("false", Schema(run).FindType("thing")!.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("False", RunProbe(run, "Sample.Model.Probe", "Run"));

        var differs = Run("""
            public abstract record BaseThing
            {
                public abstract bool On { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing(bool On) : BaseThing, IEntry
            {
                [Title] public required string Name { get; init; }
                public Thing() : this(true)
                {
                }
            }
            """);
        Assert.DoesNotContain(differs.GeneratorDiagnostics, d => d.Id == "ARN0045");
        var warning = Assert.Single(differs.GeneratorDiagnostics, d => d.Id == "ARN0052");
        Assert.Contains("On", warning.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("emitted")]
    [InlineData("compilation")]
    public void A_Default_on_a_base_returning_getter_stands_unchecked_when_the_base_is_a_library(string kind)
    {
        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.Readless.Library", """
            using Aronia;
            namespace Sample.Readless.Library;
            public abstract record BaseThing
            {
                public virtual bool On { get; init; } = true;
                public virtual int N { get; init; } = 7;
            }
            """);
        var reference = kind == "emitted" ? compiled.Reference : compiled.CompilationReference;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], Source("""
            [Entry("thing")]
            public sealed record Thing : Sample.Readless.Library.BaseThing, IEntry
            {
                [Title] public required string Name { get; init; }
                [Default(true)] public override bool On { get => base.On; init => base.On = value; }
                [Default(7)] public override int N { get => base.N; init => base.N = value; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var thing = new Thing { Name = "x" };
                    return thing.On + "|" + thing.N;
                }
            }
            """));
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var thing = Schema(run).FindType("thing")!;
        Assert.Equal("true", thing.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("7", thing.FindField("n")!.Manifest.Default!.ToJsonString());
        Assert.Equal("True|7", RunProbe(run, "Sample.Model.Probe", "Run", ("Sample.Readless.Library", compiled.Image)));

        var quiet = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], Source("""
            [Entry("quiet")]
            public sealed record Quiet : Sample.Readless.Library.BaseThing, IEntry
            {
                [Title] public required string Name { get; init; }
                public override bool On { get => base.On; init => base.On = value; }
                public override int N { get => base.N; init => base.N = value; }
            }
            """));
        Assert.Empty(quiet.GeneratorDiagnostics);
        var quietType = Schema(quiet).FindType("quiet")!;
        Assert.Equal("false", quietType.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("0", quietType.FindField("n")!.Manifest.Default!.ToJsonString());
    }

    [Fact]
    public void A_Default_on_a_base_returning_getter_stands_unchecked_over_a_source_getter_that_is_not_a_backing_field()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                private bool _on = true;
                public virtual bool On { get => _on; init => _on = value; }
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Title] public required string Name { get; init; }
                [Default(true)] public override bool On { get => base.On; init => base.On = value; }
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.On.ToString();
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("true", Schema(run).FindType("thing")!.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("True", RunProbe(run, "Sample.Model.Probe", "Run"));

        var quiet = Run("""
            public abstract record BaseThing
            {
                private bool _on = true;
                public virtual bool On { get => _on; init => _on = value; }
            }
            [Entry("quiet")]
            public sealed record Quiet : BaseThing, IEntry
            {
                [Title] public required string Name { get; init; }
                public override bool On { get => base.On; init => base.On = value; }
            }
            """);
        var quietDiagnostic = Assert.Single(quiet.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("On", quietDiagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("[Default", quietDiagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_non_redeclared_field_with_any_other_getter_needs_its_own_Default()
    {
        var missing = Run("""
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                private readonly bool _on = true;
                [Title] public required string Name { get; init; }
                public bool On { get => _on; init => _on = value; }
            }
            """);
        var diagnostic = Assert.Single(missing.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("On", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("[Default", diagnostic.GetMessage(), StringComparison.Ordinal);

        var accepted = Run("""
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                private readonly bool _on = true;
                [Title] public required string Name { get; init; }
                [Default(true)] public bool On { get => _on; init => _on = value; }
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.On.ToString();
            }
            """);
        Assert.Empty(accepted.GeneratorDiagnostics);
        Assert.Empty(accepted.CompileErrors);
        Assert.Equal("true", Schema(accepted).FindType("thing")!.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("True", RunProbe(accepted, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_base_returning_getter_whose_base_default_cannot_be_read_asks_for_Default_on_this_field()
    {
        var missing = Run("""
            public abstract record Root
            {
                [Title] public string? Name { get; init; }
                public virtual int N { get; init; } = 6;
            }
            public abstract record Middle : Root
            {
                public override int N { get; init; } = Compute();
                private static int Compute() => 4;
            }
            [Entry("thing")]
            public sealed record Thing : Middle, IEntry
            {
                public override int N { get => base.N; init => base.N = value; }
            }
            """);
        var diagnostic = Assert.Single(missing.GeneratorDiagnostics);
        Assert.Equal("ARN0012", diagnostic.Id);
        Assert.Contains("N", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("[Default", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("initializer", diagnostic.GetMessage(), StringComparison.OrdinalIgnoreCase);

        var accepted = Run("""
            public abstract record Root
            {
                [Title] public string? Name { get; init; }
                public virtual int N { get; init; } = 6;
            }
            public abstract record Middle : Root
            {
                public override int N { get; init; } = Compute();
                private static int Compute() => 4;
            }
            [Entry("thing")]
            public sealed record Thing : Middle, IEntry
            {
                [Default(4)] public override int N { get => base.N; init => base.N = value; }
            }
            public static class Probe
            {
                public static string Run() => new Thing().N.ToString();
            }
            """);
        Assert.Empty(accepted.GeneratorDiagnostics);
        Assert.Empty(accepted.CompileErrors);
        Assert.Equal("4", Schema(accepted).FindType("thing")!.FindField("n")!.Manifest.Default!.ToJsonString());
        Assert.Equal("4", RunProbe(accepted, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_positional_list_with_Default_asks_for_an_ordinary_property_with_an_initializer()
    {
        var run = Run("""
            [Entry("thing")]
            public sealed record Thing([property: Default("a")] IReadOnlyList<string> Tags) : IEntry
            {
                public Thing() : this(["a"]) { }
                [Title] public required string Name { get; init; }
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("Tags", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("ordinary property", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("initializer", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_partial_property_reads_its_getter_and_initializer_from_the_implementation_part()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool On { get; init; } = true;
            }
            [Entry("thing")]
            public sealed partial record Thing : BaseThing, IEntry
            {
                public override partial bool On { get; init; }
            }
            public sealed partial record Thing
            {
                public override partial bool On { get => base.On; init => base.On = value; }
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.On.ToString();
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("true", Schema(run).FindType("thing")!.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("True", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void Every_declaration_form_lands_in_the_expected_row()
    {
        var run = Run("""
            public abstract record BaseThing<T>
            {
                [Title] public string? Name { get; init; }
                [Default(true)] public virtual bool BlockBacking { get; init; } = true;
                [Default(true)] public virtual bool BlockBase { get; init; } = true;
                [Default(true)] public virtual bool ExpressionBacking { get; init; } = true;
                [Default(true)] public virtual bool ExpressionBase { get; init; } = true;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing<string>, IEntry
            {
                [Default(true)] public override bool BlockBacking { get { return field; } init { field = value; } } = true;
                [Default(true)] public override bool BlockBase { get { return base.BlockBase; } init { base.BlockBase = value; } }
                [Default(true)] public override bool ExpressionBacking { get => field; init => field = value; } = true;
                [Default(true)] public override bool ExpressionBase { get => base.ExpressionBase; init => base.ExpressionBase = value; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var thing = new Thing { Name = "x" };
                    return $"{thing.BlockBacking}|{thing.BlockBase}|{thing.ExpressionBacking}|{thing.ExpressionBase}";
                }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var thing = Schema(run).FindType("thing")!;
        foreach (var key in new[] { "blockBacking", "blockBase", "expressionBacking", "expressionBase" })
        {
            Assert.Equal("true", thing.FindField(key)!.Manifest.Default!.ToJsonString());
        }
        Assert.Equal("True|True|True|True", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_library_base_Default_is_read_and_a_difference_is_reported()
    {
        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.Defaulted.Library", """
            using Aronia;
            namespace Sample.Defaulted.Library;
            public abstract record BaseThing
            {
                [Default(true)] public virtual bool On { get; init; } = true;
            }
            """);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [compiled.Reference], Source("""
            [Entry("thing")]
            public sealed record Thing : Sample.Defaulted.Library.BaseThing, IEntry
            {
                [Title] public required string Name { get; init; }
                [Default(false)] public override bool On { get => base.On; init => base.On = value; }
            }
            """));
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("On", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_initializer_that_cannot_be_evaluated_leaves_the_base_default_not_read()
    {
        var run = Run("""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual int N { get; init; } = Compute();
                private static int Compute() => 7;
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                [Default(7)] public override int N { get => base.N; init => base.N = value; }
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.N.ToString();
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("7", Schema(run).FindType("thing")!.FindField("n")!.Manifest.Default!.ToJsonString());
        Assert.Equal("7", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_generated_partial_implementation_in_another_source_tree_is_read()
    {
        var model = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Aronia;
            [assembly: VisibilityGroup("members")]
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual bool On { get; init; } = true;
            }
            [Entry("thing")]
            public sealed partial record Thing : BaseThing, IEntry
            {
                public override partial bool On { get; init; }
            }
            """;
        var generated = """
            // <auto-generated/>
            namespace Sample.Model;
            public sealed partial record Thing
            {
                public override partial bool On { get => base.On; init => base.On = value; }
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.On.ToString();
            }
            """;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), model, generated);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("true", Schema(run).FindType("thing")!.FindField("on")!.Manifest.Default!.ToJsonString());
        Assert.Equal("True", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Theory]
    [InlineData("int", "6", "{ get => base.X + 1; init => base.X = value; }", "ARN0045")]
    [InlineData("bool", "true", "{ get => !base.X; init => base.X = value; }", "ARN0045")]
    [InlineData("int", "6", "{ get; init; } = Compute();", "ARN0012")]
    [InlineData("string", "\"base\"", "{ get; init; }", "ARN0012")]
    public void A_getter_returning_the_base_field_reports_a_middle_declaration_whose_default_cant_be_read(string type, string root, string middle, string id)
    {
        foreach (var leaf in new[] { "", $"public override {type} X {{ get => base.X; init => base.X = value; }}" })
        {
            var run = Run($$"""
                public abstract record Root
                {
                    [Title] public string? Name { get; init; }
                    public virtual {{type}} X { get; init; } = {{root}};
                }
                public abstract record Middle : Root
                {
                    public override {{type}} X {{middle}}
                    private static int Compute() => 4;
                }
                [Entry("thing")]
                public sealed record Thing : Middle, IEntry
                {
                    {{leaf}}
                }
                """);
            Assert.Equal(id, Assert.Single(run.GeneratorDiagnostics).Id);
        }
    }

    [Fact]
    public void Positional_lists_and_references_start_empty()
    {
        var run = Run("""
            public abstract record BaseThing(IReadOnlyList<string> Tags);
            [Entry("inherited")]
            public sealed record Inherited() : BaseThing([]), IEntry
            {
                [Title] public string? Name { get; init; }
            }
            [Entry("own")]
            public sealed record Own(IReadOnlyList<string> Tags, Refs<Own> Others) : IEntry
            {
                public Own() : this([], []) { }
                [Title] public string? Name { get; init; }
            }
            public abstract record AbstractThing
            {
                public abstract IReadOnlyList<string> Tags { get; init; }
            }
            [Entry("redeclared")]
            public sealed record Redeclared(IReadOnlyList<string> Tags) : AbstractThing, IEntry
            {
                public Redeclared() : this([]) { }
                [Title] public string? Name { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var schema = Schema(run);
        Assert.Equal("[]", schema.FindType("inherited")!.FindField("tags")!.Manifest.Default!.ToJsonString());
        Assert.Equal("[]", schema.FindType("own")!.FindField("tags")!.Manifest.Default!.ToJsonString());
        Assert.Equal("[]", schema.FindType("own")!.FindField("others")!.Manifest.Default!.ToJsonString());
        Assert.Equal("[]", schema.FindType("redeclared")!.FindField("tags")!.Manifest.Default!.ToJsonString());
    }

    [Theory]
    [InlineData("", " = 5;", "")]
    [InlineData("", "", " = 5;")]
    [InlineData("override ", " = 5;", "")]
    [InlineData("override ", "", " = 5;")]
    [InlineData("[Default(5)] override ", " = 5;", "")]
    [InlineData("[Default(5)] override ", "", " = 5;")]
    public void A_partial_property_has_the_initializer_of_whichever_part_has_one(string modifier, string declaring, string implementing)
    {
        var attribute = modifier.StartsWith('[') ? "[Default(5)] " : "";
        var redeclares = modifier.Contains("override", StringComparison.Ordinal);
        var keyword = redeclares ? "override " : "";
        var run = Run($$"""
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                {{(redeclares ? "public virtual int N { get; init; } = 6;" : "")}}
            }
            [Entry("thing")]
            public sealed partial record Thing : BaseThing, IEntry
            {
                {{attribute}}public {{keyword}}partial int N { get; init; }{{declaring}}
                public Thing() { N = 5; }
            }
            public sealed partial record Thing
            {
                public {{keyword}}partial int N { get => field; init => field = value; }{{implementing}}
            }
            public static class Probe
            {
                public static string Run() => new Thing { Name = "x" }.N.ToString();
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("5", Schema(run).FindType("thing")!.FindField("n")!.Manifest.Default!.ToJsonString());
        Assert.Equal("5", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Theory]
    [InlineData("RichText", "RichText.Empty")]
    [InlineData("Settings", "new()")]
    public void A_kind_without_a_constant_default_keeps_the_nearest_base_default_and_gets_no_Default_advice(string type, string empty)
    {
        string Model(string root, string middle) => $$"""
            [Component("note")]
            public sealed record Note : IComponent
            {
                [Title] public string? Text { get; init; }
            }
            public sealed record Settings
            {
                public bool On { get; init; }
            }
            public abstract record Root
            {
                private {{type}} _root = {{empty}};
                public virtual {{type}} X {{root}}
            }
            public abstract record Middle : Root
            {
                {{middle}}
            }
            [Entry("thing")]
            public sealed record Thing : Middle, IEntry
            {
                [Title] public required string Name { get; init; }
                private {{type}} _own = {{empty}};
                public override {{type}} X { get => _own; init => _own = value; }
            }
            [Entry("other")]
            public sealed record Other : Middle, IEntry
            {
                [Title] public required string Name { get; init; }
                public override {{type}} X { get => base.X; init => base.X = value; }
            }
            """;

        var direct = Run(Model($"{{ get; init; }} = {empty};", ""));
        Assert.Empty(direct.GeneratorDiagnostics);
        var expected = Schema(direct).FindType("thing")!.FindField("x")!.Manifest.Default!.ToJsonString();

        // Only the declaration in between has no default. The field that returns it says so, the other one skips it.
        var skipped = Run(Model($"{{ get; init; }} = {empty};", $"public override {type} X {{ get; init; }}"));
        var diagnostic = Assert.Single(skipped.GeneratorDiagnostics, d => d.Id == "ARN0012");
        Assert.DoesNotContain("[Default", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var alone = Run(Model($"{{ get; init; }} = {empty};", $"public override {type} X {{ get; init; }}")
            .Replace("[Entry(\"other\")]\npublic sealed record Other : Middle, IEntry", "public abstract record Other : Middle", StringComparison.Ordinal));
        Assert.Empty(alone.GeneratorDiagnostics);
        Assert.Equal(expected, Schema(alone).FindType("thing")!.FindField("x")!.Manifest.Default!.ToJsonString());
    }

    [Theory]
    [InlineData("abstractOverride", 0)]
    [InlineData("abstractOverride", 5)]
    [InlineData("baseReturning", 0)]
    [InlineData("baseReturning", 5)]
    [InlineData("own", 0)]
    [InlineData("own", 5)]
    public void A_positional_scalar_Default_is_checked_against_the_C_sharp_default(string shape, int value)
    {
        var source = shape switch
        {
            "abstractOverride" => $$"""
                public abstract record BaseThing
                {
                    [Default({{value}})] public abstract int X { get; init; }
                }
                [Entry("thing")]
                public sealed partial record Thing(int X) : BaseThing, IEntry
                {
                    public Thing() : this(0) { }
                    [Title] public string? Name { get; init; }
                }
                public static class Probe
                {
                    public static string Run() => new Thing().X.ToString();
                }
                """,
            "baseReturning" => $$"""
                public abstract record BaseThing([property: Default({{value}})] int X);
                [Entry("thing")]
                public sealed partial record Thing : BaseThing, IEntry
                {
                    public Thing() : base(0) { }
                    [Title] public string? Name { get; init; }
                    public new int X { get => base.X; init => base.X = value; }
                }
                public static class Probe
                {
                    public static string Run() => new Thing().X.ToString();
                }
                """,
            _ => $$"""
                [Entry("thing")]
                public sealed partial record Thing([property: Default({{value}})] int X) : IEntry
                {
                    public Thing() : this(0) { }
                    [Title] public string? Name { get; init; }
                }
                public static class Probe
                {
                    public static string Run() => new Thing().X.ToString();
                }
                """,
        };
        var run = Run(source);
        Assert.Empty(run.CompileErrors);
        if (value == 0)
        {
            Assert.Empty(run.GeneratorDiagnostics);
            Assert.Equal("0", Schema(run).FindType("thing")!.FindField("x")!.Manifest.Default!.ToJsonString());
            Assert.Equal("0", RunProbe(run, "Sample.Model.Probe", "Run"));
        }
        else
        {
            var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
            var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains("ordinary property", message, StringComparison.Ordinal);
            Assert.Contains("initializer", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_positional_value_with_Default_asks_for_an_ordinary_property_with_an_initializer()
    {
        var run = Run("""
            [Entry("thing")]
            public sealed record Thing([property: Default(5)] int N) : IEntry
            {
                public Thing() : this(5) { }
                [Title] public string? Name { get; init; }
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("N", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("ordinary property", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("initializer", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("positional list", diagnostic.GetMessage(), StringComparison.Ordinal);

        var ordinary = Run("""
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                [Default(5)] public int N { get; init; } = 4;
            }
            """);
        var mismatch = Assert.Single(ordinary.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("initializer doesn't match [Default", mismatch.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("ordinary property", mismatch.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_list_of_plain_objects_takes_an_empty_initializer_or_required()
    {
        var run = Run("""
            public sealed record Setting
            {
                public bool On { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                public IReadOnlyList<Setting> Empty { get; init; } = [];
                public IReadOnlyList<Setting> Array { get; init; } = new Setting[] { };
                public required IReadOnlyList<Setting> Required { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var thing = Schema(run).FindType("thing")!;
        Assert.Equal("[]", thing.FindField("empty")!.Manifest.Default!.ToJsonString());
        Assert.Equal("[]", thing.FindField("array")!.Manifest.Default!.ToJsonString());
        Assert.True(thing.FindField("required")!.Required);
        Assert.Null(thing.FindField("required")!.Manifest.Default);
    }

    [Fact]
    public void A_list_of_plain_objects_without_an_empty_initializer_has_no_recordable_default()
    {
        foreach (var declaration in new[]
        {
            "public IReadOnlyList<Setting> Value { get; init; }",
            "public IReadOnlyList<Setting> Value { get; init; } = [new()];",
            "public IReadOnlyList<Setting> Value { get; init; } = new System.Collections.Generic.List<Setting>();",
        })
        {
            var run = Run($$"""
                public sealed record Setting
                {
                    public bool On { get; init; }
                }
                [Entry("thing")]
                public sealed record Thing : IEntry
                {
                    [Title] public required string Name { get; init; }
                    {{declaration}}
                }
                """);
            var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0012");
            var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains("required", message, StringComparison.Ordinal);
            Assert.Contains("= []", message, StringComparison.Ordinal);
            Assert.DoesNotContain("nullable", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("[Default", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Default_on_a_list_of_plain_objects_does_not_ask_for_Default()
    {
        var run = Run("""
            public sealed record Setting
            {
                public bool On { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                [Default(1)] public IReadOnlyList<Setting> Settings { get; init; } = [];
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("remove the attribute and write '= []'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("[Default(…)]", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_nullable_list_of_plain_objects_is_refused_like_any_nullable_list()
    {
        var run = Run("""
            public sealed record Setting
            {
                public bool On { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                public IReadOnlyList<Setting>? Settings { get; init; } = [];
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0001");
        Assert.Contains("a list is never null", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("= []", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void Lists_of_plain_objects_in_a_derived_type_follow_the_getter_rules()
    {
        var run = Run("""
            public sealed record Setting
            {
                public bool On { get; init; }
            }
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual IReadOnlyList<Setting> Settings { get; init; } = [];
            }
            [Entry("backing")]
            public sealed record Backing : BaseThing, IEntry
            {
                public override IReadOnlyList<Setting> Settings { get; init; } = [];
            }
            [Entry("redeclared")]
            public sealed record Redeclared : BaseThing, IEntry
            {
                public new IReadOnlyList<Setting> Settings { get; init; } = [];
            }
            [Entry("base")]
            public sealed record BaseReturning : BaseThing, IEntry
            {
                public override IReadOnlyList<Setting> Settings { get => base.Settings; init => base.Settings = value; }
            }
            [Entry("other")]
            public sealed record Other : BaseThing, IEntry
            {
                public override IReadOnlyList<Setting> Settings { get => field; init => field = value; } = [];
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var schema = Schema(run);
        foreach (var key in new[] { "backing", "redeclared", "base", "other" })
        {
            Assert.Equal("[]", schema.FindType(key)!.FindField("settings")!.Manifest.Default!.ToJsonString());
        }

        var missing = Run("""
            public sealed record Setting
            {
                public bool On { get; init; }
            }
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual IReadOnlyList<Setting> Settings { get; init; } = [];
            }
            [Entry("thing")]
            public sealed record Thing : BaseThing, IEntry
            {
                public override IReadOnlyList<Setting> Settings { get; init; }
            }
            """);
        var diagnostic = Assert.Single(missing.GeneratorDiagnostics, d => d.Id == "ARN0012");
        Assert.Contains("= []", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("[Default", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_required_list_of_plain_objects_round_trips_through_the_generated_serializer()
    {
        var run = Run("""
            public sealed record Setting
            {
                public bool On { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                public required IReadOnlyList<Setting> Settings { get; init; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var info = SampleModel.Model.Find<Thing>()!;
                    var fields = info.ToFields(new Thing { Name = "x", Settings = [new Setting { On = true }] });
                    var read = info.FromFields(fields);
                    return fields["settings"]!.ToJsonString() + "|" + read.Settings.Count + "|" + read.Settings[0].On;
                }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("[{\"fields\":{\"on\":true}}]|1|True", RunProbe(run, "Sample.Model.Probe", "Run"));
    }

    [Fact]
    public void A_list_of_plain_objects_from_a_compiled_package_records_empty()
    {
        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.ObjectPackage", """
            using System.Collections.Generic;
            using Aronia;
            [assembly: ContentPackage("obj")]
            namespace Sample.ObjectPackage;
            public sealed record Setting
            {
                public bool On { get; init; }
            }
            [Entry("objThing")]
            public sealed record Thing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public IReadOnlyList<Setting> Settings { get; init; } = [];
            }
            """);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [compiled.Reference], Source("""
            [ContentModel(Include = typeof(Sample.ObjectPackage.Thing))]
            public sealed partial class SampleModel;
            """));
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("[]", Schema(run).FindType("objThing")!.FindField("settings")!.Manifest.Default!.ToJsonString());
    }

    [Fact]
    public void Positional_lists_of_plain_objects_start_empty()
    {
        var run = Run("""
            public sealed record Setting
            {
                public bool On { get; init; }
            }
            [Entry("thing")]
            public sealed record Thing(IReadOnlyList<Setting> Settings) : IEntry
            {
                public Thing() : this([]) { }
                [Title] public required string Name { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("[]", Schema(run).FindType("thing")!.FindField("settings")!.Manifest.Default!.ToJsonString());
    }

    [Theory]
    [InlineData("Link", "Link.External(\"https://example.com\")")]
    [InlineData("DateOnly", "new(2020, 1, 1)")]
    [InlineData("TimeOnly", "new(12, 0)")]
    [InlineData("DateTimeOffset", "DateTimeOffset.UnixEpoch")]
    [InlineData("GeoPoint", "new(59.9, 10.7)")]
    [InlineData("System.Text.Json.JsonElement", "default")]
    [InlineData("IReadOnlyList<DateOnly>", "[new(2020, 1, 1)]")]
    public void A_kind_that_cannot_take_Default_is_never_asked_for_one(string type, string value)
    {
        foreach (var getter in new[] { "_own", "base.X" })
        {
            var inherits = getter == "base.X";
            var run = Run($$"""
                public abstract record Root
                {
                    [Title] public required string Name { get; init; }
                    {{(inherits ? $"public virtual {type} X {{ get; init; }} = {value};" : "")}}
                }
                [Entry("thing")]
                public sealed record Thing : Root, IEntry
                {
                    private {{type}} _own = {{value}};
                    public {{(inherits ? "override " : "")}}{{type}} X { get => {{getter}}; init => {{(inherits ? "base.X" : "_own")}} = value; }
                }
                """);
            var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Equal("ARN0012", diagnostic.Id);
            Assert.DoesNotContain("[Default", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }
    }
}
