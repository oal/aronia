using System.Reflection;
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

    private static string RunProbe(GeneratorHarness.Run run, string type, string method)
    {
        using var stream = new MemoryStream();
        var emitted = run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        var assembly = Assembly.Load(stream.ToArray());
        return (string)assembly.GetType(type)!.GetMethod(method)!.Invoke(null, null)!;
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
        Assert.Empty(run.GeneratorDiagnostics);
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
        Assert.Empty(run.GeneratorDiagnostics);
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
    public void An_overridden_computed_property_inherits_Computed_while_a_new_one_does_not()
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
        Assert.Equal(["length"], thing.Computed.Select(c => c.Key));
    }
}
