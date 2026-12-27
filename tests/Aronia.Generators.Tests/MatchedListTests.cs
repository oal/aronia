using System.Globalization;
using Aronia.Schema;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// Matched lists and invariant item fields (issue #826, part 1; docs/spec/03-content-model.md#components):
/// [Matched] on a localized Components&lt;T&gt; field, [Invariant] on a field of an item, the manifest's members and
/// the generator's diagnostics.
/// </summary>
public sealed class MatchedListTests
{
    private const string Header = """
        using System.Collections.Generic;
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en", "nb")] public sealed partial class MainSite : ISite;
        """;

    private const string Model = Header + """
        [Entry("form"), Localized]
        public sealed partial record Form : IEntry
        {
            [Title] public required string Name { get; init; }
            [Matched] public Components<Input> Inputs { get; init; } = [];
            public Components<Input> ExtraInputs { get; init; } = [];
            public Components<Note> Notes { get; init; } = [];
        }
        [Component("input")] public sealed record Input : IComponent
        {
            [Invariant] public string? Name { get; init; }
            public string? Label { get; init; }
            public Components<Option> Options { get; init; } = [];
            public IReadOnlyList<Choice> Choices { get; init; } = [];
        }
        [Component("option")] public sealed record Option : IComponent
        {
            [Invariant] public string? Value { get; init; }
            public string? Text { get; init; }
        }
        public sealed record Choice
        {
            [Invariant] public string? Code { get; init; }
            public string? Text { get; init; }
        }
        [Component("note")] public sealed record Note : IComponent
        {
            public string? Text { get; init; }
        }
        [Component("shared", Standalone = true), Localized] public sealed record Shared : IComponent
        {
            [Invariant] public string? Code { get; init; }
            public string? Label { get; init; }
        }
        """;

    private static GeneratorHarness.Run Run(string declarations) =>
        GeneratorHarness.RunGenerator(new ModelGenerator(), Header + "\n" + declarations);

    [Fact]
    public void Records_matched_lists_and_invariant_item_fields_in_the_manifest()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Model);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Snapshot.Match("Matched.aronia.schema", run.Source("aronia.schema.g.cs"));
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"key\": \"inputs\",\n          \"kind\": \"components\",", manifest, StringComparison.Ordinal);
        Assert.Contains("\"localized\": true,\n          \"matched\": true,", manifest, StringComparison.Ordinal);
        Assert.Contains("\"key\": \"name\",\n          \"kind\": \"text\",", manifest, StringComparison.Ordinal);
        Assert.Contains("\"localized\": false,\n          \"matchedInvariant\": true,", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void Matched_on_another_kind_of_field_names_the_field_and_kind()
    {
        var run = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public string? Text { get; init; }
            }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0046", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("[Matched] on 'Form.Text' doesn't apply: it is a text field; [Matched] is for a localized Components<T> field", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Every_invariant_item_field_the_core_reaches_in_a_matched_item_is_marked_by_the_generator()
    {
        var run = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public Components<Input> Inputs { get; init; } = [];
                public Components<Shared> Ordinary { get; init; } = [];
            }
            [Component("input")] public sealed partial record Input : IComponent
            {
                [Invariant] public string? Name { get; init; }
                public string? Label { get; init; }
                public Components<Option> Options { get; init; } = [];
                public IReadOnlyList<Choice> Choices { get; init; } = [];
                public Component<Node>? Root { get; init; }
                public Components<Node> Children { get; init; } = [];
                public Component<Shared>? SharedItem { get; init; }
                public RichText<RichChild> Body { get; init; } = RichText<RichChild>.Empty;
                [Invariant] public Component<Frozen>? Frozen { get; init; }
            }
            [Component("option")] public sealed partial record Option : IComponent
            {
                [Invariant] public string? Value { get; init; }
                public string? Text { get; init; }
            }
            public sealed record Choice
            {
                [Invariant] public string? Code { get; init; }
                public string? Text { get; init; }
            }
            [Component("node")] public sealed partial record Node : IComponent
            {
                [Invariant] public string? Code { get; init; }
                public string? Label { get; init; }
                public Components<Node> Children { get; init; } = [];
            }
            [Component("richChild")] public sealed partial record RichChild : IComponent
            {
                public string? Text { get; init; }
            }
            [Component("frozen")] public sealed partial record Frozen : IComponent
            {
                [Invariant] public string? Code { get; init; }
                public string? Text { get; init; }
            }
            [Component("shared", Standalone = true), Localized] public sealed partial record Shared : IComponent
            {
                [Invariant] public string? Code { get; init; }
                public string? Label { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        const string marker = "ManifestJson = \"\"\"\"\n";
        var generated = run.Source("aronia.schema.g.cs");
        var start = generated.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var manifestJson = generated[start..generated.IndexOf("\"\"\"\";", start, StringComparison.Ordinal)];
        var schema = ContentSchema.Parse(manifestJson);
        var reached = new Dictionary<string, FieldSchema>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Descend(FieldSchema field, MatchedContext child)
        {
            if (child != MatchedContext.MatchedItem)
            {
                return;
            }
            if (field.Kind is FieldKind.Component or FieldKind.Components)
            {
                foreach (var key in field.Components)
                {
                    if (schema.FindType(key) is { } type && seen.Add("t:" + key))
                    {
                        WalkType(type);
                    }
                }
            }
            else if (field.Kind is FieldKind.Object or FieldKind.Objects && field.Object is { } obj && seen.Add("o:" + obj.Name))
            {
                WalkObject(obj);
            }
        }
        void WalkType(ContentTypeSchema type)
        {
            foreach (var field in type.Fields)
            {
                reached[$"t:{type.Key}:{field.Key}"] = field;
                Descend(field, field.ChildContext(MatchedContext.MatchedItem));
            }
        }
        void WalkObject(ObjectSchema obj)
        {
            foreach (var field in obj.Fields)
            {
                reached[$"o:{obj.Name}:{field.Key}"] = field;
                Descend(field, field.ChildContext(MatchedContext.MatchedItem));
            }
        }
        var root = schema.FindType("form")!.FindField("inputs")!;
        Descend(root, root.ChildContext(MatchedContext.Entry));

        Assert.Contains("t:input:name", reached.Keys);
        Assert.Contains("t:option:value", reached.Keys);
        Assert.Contains("o:Choice:code", reached.Keys);
        Assert.Contains("t:node:code", reached.Keys);
        Assert.Contains("t:shared:code", reached.Keys);
        Assert.DoesNotContain("t:richChild:text", reached.Keys);
        foreach (var (id, field) in reached)
        {
            if (field.IsItemInvariant(MatchedContext.MatchedItem))
            {
                Assert.True(field.Manifest.MatchedInvariant, $"{id} is invariant in a matched item but the generator did not mark matchedInvariant");
            }
        }
        var marked = schema.Types.SelectMany(t => t.Fields.Select(f => ("t:" + t.Key + ":" + f.Key, f)))
            .Concat(schema.Objects.SelectMany(o => o.Fields.Select(f => ("o:" + o.Name + ":" + f.Key, f))))
            .Where(p => p.Item2.Manifest.MatchedInvariant)
            .Select(p => p.Item1)
            .ToHashSet(StringComparer.Ordinal);
        // The core's answer is the generator's mark, so each invariant field the walk reaches is named here.
        foreach (var id in new[] { "t:input:name", "t:option:value", "o:Choice:code", "t:node:code", "t:shared:code" })
        {
            Assert.Contains(id, marked);
        }
        Assert.Contains("t:frozen:code", marked);
        Assert.DoesNotContain("t:frozen:code", reached.Keys);
        Assert.DoesNotContain("t:richChild:text", marked);
    }

    [Fact]
    public void Matched_on_an_objects_field_uses_the_right_article()
    {
        var run = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public IReadOnlyList<Choice> Choices { get; init; } = [];
            }
            public sealed record Choice { public string? Label { get; init; } }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0046", diagnostic.Id);
        Assert.Equal("[Matched] on 'Form.Choices' doesn't apply: it is an objects field; [Matched] is for a localized Components<T> field", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Matched_on_a_field_that_is_not_localized_says_so()
    {
        var run = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Invariant, Matched] public Components<Input> Inputs { get; init; } = [];
            }
            [Component("input")] public sealed partial record Input : IComponent { public string? Text { get; init; } }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0046", diagnostic.Id);
        Assert.Equal("[Matched] on 'Form.Inputs' doesn't apply: the field isn't localized; mark it [Localized] or make 'Form' localized", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Matched_on_a_page_or_component_with_no_languages_says_it_has_none()
    {
        var run = Run("""
            [Entry("form")]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public Components<Input> Inputs { get; init; } = [];
            }
            [Component("input")] public sealed partial record Input : IComponent { public string? Text { get; init; } }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0046", diagnostic.Id);
        Assert.Equal("[Matched] on 'Form.Inputs' doesn't apply: 'Form' has no languages (no field is localized), so a matched list has none to keep alike", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Matched_inside_a_component_that_is_only_embedded_always_says_why()
    {
        var run = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                public Components<Input> Inputs { get; init; } = [];
            }
            [Component("input")] public sealed partial record Input : IComponent
            {
                [Matched] public Components<Option> Options { get; init; } = [];
            }
            [Component("option")] public sealed partial record Option : IComponent { public string? Text { get; init; } }
            """);

        const string Why = "which is only ever embedded: a list inside a matched item is matched already, and a list inside an ordinary item has no counterpart in the other languages, so there is nothing to pair";
        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0046", diagnostic.Id);
        Assert.Equal($"[Matched] on 'Input.Options' doesn't apply: it is inside the component type 'Input', {Why}", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Matched_on_a_localized_standalone_component_field_is_allowed_even_when_it_is_also_embedded()
    {
        var run = Run("""
            [Entry("form")]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                public Components<Shared> Inputs { get; init; } = [];
            }
            [Component("shared", Standalone = true), Localized]
            public sealed partial record Shared : IComponent
            {
                [Title] public required string Name { get; init; }
                [Matched] public Components<Option> Options { get; init; } = [];
            }
            [Component("option")] public sealed partial record Option : IComponent { public string? Text { get; init; } }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Contains("\"key\": \"options\",\n          \"kind\": \"components\",", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
        Assert.Contains("\"localized\": true,\n          \"matched\": true,", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void Matched_inside_a_plain_object_says_why()
    {
        var run = Run("""
            [Entry("form")]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                public Choice Choice { get; init; } = new();
            }
            public sealed record Choice
            {
                [Matched] public Components<Option> Options { get; init; } = [];
            }
            [Component("option")] public sealed partial record Option : IComponent { public string? Text { get; init; } }
            """);

        const string Why = "which is only ever embedded: a list inside a matched item is matched already, and a list inside an ordinary item has no counterpart in the other languages, so there is nothing to pair";
        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0046", diagnostic.Id);
        Assert.Equal($"[Matched] on 'Choice.Options' doesn't apply: it is inside the plain object type 'Choice', {Why}", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Invariant_on_an_item_field_outside_a_matched_list_warns()
    {
        var run = Run("""
            [Entry("form")]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                public Components<Note> Notes { get; init; } = [];
            }
            [Component("note")] public sealed partial record Note : IComponent
            {
                [Invariant] public string? Code { get; init; }
            }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0047", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("[Invariant] on 'Note.Code' does nothing outside a matched list: the component type 'Note' is not an item of any matched list in the model", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Invariant_on_a_plain_object_item_outside_a_matched_list_warns()
    {
        var run = Run("""
            [Entry("form")]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                public IReadOnlyList<Choice> Choices { get; init; } = [];
            }
            public sealed record Choice
            {
                [Invariant] public string? Code { get; init; }
            }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0047", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("[Invariant] on 'Choice.Code' does nothing outside a matched list: the plain object type 'Choice' is not an item of any matched list in the model", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Invariant_on_a_plain_object_outside_a_list_is_still_localization_misuse()
    {
        var run = Run("""
            [Entry("form")]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                public Choice Choice { get; init; } = new();
            }
            public sealed record Choice
            {
                [Invariant] public string? Code { get; init; }
            }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0021", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("[Localized]/[Invariant] on 'Choice.Code' doesn't apply: fields of plain objects belong to the field that holds them; [Invariant] on one only applies to an item of a list or a component, and 'Choice' is held only directly by an entry, page or asset", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Localization_on_a_list_of_objects_is_checked_in_an_embedded_component_and_on_an_entry()
    {
        var embedded = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                public Components<Input> Inputs { get; init; } = [];
            }
            [Component("input")] public sealed partial record Input : IComponent
            {
                [Localized] public IReadOnlyList<Choice> Choices { get; init; } = [];
            }
            public sealed record Choice { public string? Label { get; init; } }
            """);
        var either = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Localized, Invariant] public IReadOnlyList<Choice> Choices { get; init; } = [];
            }
            public sealed record Choice { public string? Label { get; init; } }
            """);

        Assert.Contains(embedded.GeneratorDiagnostics, d => d.Id == "ARN0021" &&
            d.GetMessage(CultureInfo.InvariantCulture).Contains("fields of embedded component types and plain objects belong to the part of the field that holds them", StringComparison.Ordinal));
        Assert.Contains(either.GeneratorDiagnostics, d => d.Id == "ARN0021" &&
            d.GetMessage(CultureInfo.InvariantCulture).Contains("a field can't be both [Localized] and [Invariant]", StringComparison.Ordinal));
    }

    [Fact]
    public void A_plain_object_held_by_a_single_component_is_an_item_where_component_types_are_used()
    {
        const string Package = """
            using System.Collections.Generic;
            using Aronia;
            [assembly: ContentPackage("form")]
            namespace Sample.Package;
            [Entry("formEntry")] public sealed record FormEntry : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            [Component("formInput")] public sealed record FormInput : IComponent
            {
                public FormLimits Limits { get; init; } = new();
            }
            public sealed record FormLimits
            {
                [Invariant] public string? Max { get; init; }
            }
            """;
        const string Own = """
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public Components<OwnInput> Inputs { get; init; } = [];
            }
            [Component("ownInput")] public sealed partial record OwnInput : IComponent
            {
                public OwnLimits Limits { get; init; } = new();
            }
            public sealed record OwnLimits
            {
                [Invariant] public string? Max { get; init; }
            }
            """;
        string Site(string packageList) => $$"""
            using System.Collections.Generic;
            using Aronia;
            using Sample.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(FormEntry))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en", "nb")] public sealed partial class MainSite : ISite;
            [Entry("siteForm"), Localized] public sealed partial record SiteForm : IEntry
            {
                [Title] public required string Name { get; init; }
                {{packageList}}
            }
            """;

        var packageBuilt = GeneratorHarness.RunGeneratorInAssembly("Sample.Package", new ModelGenerator(), Package);
        Assert.Empty(packageBuilt.GeneratorDiagnostics);
        Assert.Empty(packageBuilt.CompileErrors);

        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.Package", Package);
        foreach (var (kind, reference) in compiled.AllReferences())
        {
            var matched = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference],
                Site("[Matched] public Components<FormInput> Inputs { get; init; } = [];"));
            Assert.Empty(matched.GeneratorDiagnostics);
            Assert.Empty(matched.CompileErrors);
            var ordinary = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference],
                Site("public Components<FormInput> Inputs { get; init; } = [];"));
            Assert.Empty(ordinary.GeneratorDiagnostics);
            Assert.Empty(ordinary.CompileErrors);
            _ = kind;
        }

        var ownMatched = Run(Own);
        Assert.Empty(ownMatched.GeneratorDiagnostics);
        Assert.Empty(ownMatched.CompileErrors);
        var ownOrdinary = Run(Own
            .Replace("[Matched] public Components<OwnInput> Inputs { get; init; } = [];", "public Components<OwnInput> Inputs { get; init; } = [];", StringComparison.Ordinal));
        var warning = Assert.Single(ownOrdinary.GeneratorDiagnostics);
        Assert.Equal("ARN0047", warning.Id);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal("[Invariant] on 'OwnLimits.Max' does nothing outside a matched list: the plain object type 'OwnLimits' is not an item of any matched list in the model", warning.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_component_used_in_a_matched_and_an_ordinary_list_is_not_warned_about()
    {
        var run = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public Components<Input> Inputs { get; init; } = [];
                public Components<Input> ExtraInputs { get; init; } = [];
            }
            [Component("input")] public sealed partial record Input : IComponent
            {
                [Invariant] public string? Code { get; init; }
                public string? Label { get; init; }
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
    }

    [Fact]
    public void A_plain_object_in_a_matched_items_list_is_not_warned_about()
    {
        var run = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public Components<Input> Inputs { get; init; } = [];
            }
            [Component("input")] public sealed partial record Input : IComponent
            {
                public IReadOnlyList<Choice> Choices { get; init; } = [];
            }
            public sealed record Choice
            {
                [Invariant] public string? Code { get; init; }
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Contains("\"key\": \"code\",\n          \"kind\": \"text\",\n          \"format\": null,\n          \"required\": false,\n          \"nullable\": true,\n          \"localized\": false,\n          \"matchedInvariant\": true", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_single_component_in_a_matched_item_is_inside_the_matched_item_too()
    {
        var run = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public Components<Input> Inputs { get; init; } = [];
            }
            [Component("input")] public sealed partial record Input : IComponent
            {
                public Component<Note>? Note { get; init; }
            }
            [Component("note")] public sealed partial record Note : IComponent
            {
                [Invariant] public string? Code { get; init; }
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Contains("\"key\": \"code\",\n          \"kind\": \"text\",\n          \"format\": null,\n          \"required\": false,\n          \"nullable\": true,\n          \"localized\": false,\n          \"matchedInvariant\": true", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_standalone_component_used_as_a_matched_item_records_the_item_meaning_without_changing_its_own_fields()
    {
        var run = Run("""
            [Entry("form"), Localized]
            public sealed partial record Form : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public Components<Shared> Inputs { get; init; } = [];
            }
            [Component("shared", Standalone = true), Localized] public sealed partial record Shared : IComponent
            {
                [Invariant] public string? Code { get; init; }
                public string? Label { get; init; }
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"key\": \"code\",\n          \"kind\": \"text\",\n          \"format\": null,\n          \"required\": false,\n          \"nullable\": true,\n          \"localized\": false,\n          \"matchedInvariant\": true", manifest, StringComparison.Ordinal);
        // Its localized field still has the standalone component's own part flag, not an item meaning.
        Assert.Contains("\"key\": \"label\",\n          \"kind\": \"text\",\n          \"format\": null,\n          \"required\": false,\n          \"nullable\": true,\n          \"localized\": true,", manifest, StringComparison.Ordinal);
    }

    private const string Package = """
        using System.Collections.Generic;
        using Aronia;
        [assembly: ContentPackage("form")]
        namespace Sample.Package;
        [Entry("formEntry"), Localized]
        public sealed record FormEntry : IEntry
        {
            [Title] public required string Name { get; init; }
            [Matched] public Components<FormInput> Inputs { get; init; } = [];
        }
        [Component("formInput")] public sealed record FormInput : IComponent
        {
            [Invariant] public string? Code { get; init; }
            public string? Label { get; init; }
        }
        """;

    private static string PackageSite => """
        using Aronia;
        using Sample.Package;
        namespace Sample.Model;
        [ContentModel(Include = typeof(FormEntry))]
        public sealed partial class PackageModel : IContentModel;
        [Site("main", "en", "nb")] public sealed partial class MainSite : ISite;
        """;

    [Fact]
    public void A_package_records_the_same_manifest_when_read_from_each_kind_of_reference()
    {
        var built = GeneratorHarness.RunGeneratorInAssembly("Sample.Package", new ModelGenerator(), Package);
        Assert.Empty(built.GeneratorDiagnostics);
        Assert.Empty(built.CompileErrors);

        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.Package", Package);
        string? expected = null;
        foreach (var (kind, reference) in compiled.AllReferences())
        {
            var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], PackageSite);
            Assert.Empty(run.GeneratorDiagnostics);
            Assert.Empty(run.CompileErrors);
            var manifest = run.Source("aronia.schema.g.cs");
            Assert.Contains("\"localized\": true,\n          \"matched\": true,", manifest, StringComparison.Ordinal);
            Assert.Contains("\"localized\": false,\n          \"matchedInvariant\": true,", manifest, StringComparison.Ordinal);
            expected ??= manifest;
            Assert.True(expected == manifest, $"{kind}: the package's manifest differs from the first reference");
        }
    }

    [Fact]
    public void A_package_type_never_gets_the_outside_matched_list_warning()
    {
        const string WarningPackage = """
            using System.Collections.Generic;
            using Aronia;
            [assembly: ContentPackage("form")]
            namespace Sample.Package;
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            [Component("formNote")] public sealed record FormNote : IComponent
            {
                [Invariant] public string? Code { get; init; }
            }
            """;

        var built = GeneratorHarness.RunGeneratorInAssembly("Sample.Package", new ModelGenerator(), WarningPackage);
        Assert.Empty(built.GeneratorDiagnostics);
        Assert.Empty(built.CompileErrors);

        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.Package", WarningPackage);
        foreach (var (kind, reference) in compiled.AllReferences())
        {
            var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], """
                using System.Collections.Generic;
                using Aronia;
                using Sample.Package;
                namespace Sample.Model;
                [ContentModel(Include = typeof(FormEntry))]
                public sealed partial class PackageModel : IContentModel;
                [Site("main", "en", "nb")] public sealed partial class MainSite : ISite;
                [Entry("siteForm"), Localized]
                public sealed partial record SiteForm : IEntry
                {
                    [Title] public required string Name { get; init; }
                    [Matched] public Components<FormNote> Inputs { get; init; } = [];
                }
                """);
            Assert.Empty(run.GeneratorDiagnostics);
            Assert.Empty(run.CompileErrors);
            _ = kind;
        }
    }

    [Fact]
    public void A_package_build_and_the_site_report_the_same_matched_misuse_error()
    {
        const string BadPackage = """
            using System.Collections.Generic;
            using Aronia;
            [assembly: ContentPackage("form")]
            namespace Sample.Package;
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public required string Name { get; init; }
                [Matched] public Components<FormInput> Inputs { get; init; } = [];
            }
            [Component("formInput")] public sealed record FormInput : IComponent
            {
                public string? Label { get; init; }
            }
            """;
        const string Expected = "'FormEntry' in assembly 'Sample.Package': [Matched] on 'FormEntry.Inputs' doesn't apply: 'FormEntry' has no languages (no field is localized), so a matched list has none to keep alike (ARN0046)";

        var built = GeneratorHarness.RunGeneratorInAssembly("Sample.Package", new ModelGenerator(), BadPackage);
        var fromBuild = Assert.Single(built.GeneratorDiagnostics, d => d.Id == "ARN0044");
        Assert.Equal(DiagnosticSeverity.Error, fromBuild.Severity);
        Assert.Equal(Expected, fromBuild.GetMessage(CultureInfo.InvariantCulture));

        var compiled = GeneratorHarness.CompileAssemblyImage("Sample.Package", BadPackage);
        foreach (var (kind, reference) in compiled.AllReferences())
        {
            var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], """
                using Aronia;
                using Sample.Package;
                namespace Sample.Model;
                [ContentModel(Include = typeof(FormEntry))]
                public sealed partial class PackageModel : IContentModel;
                [Site("main", "en", "nb")] public sealed partial class MainSite : ISite;
                """);
            var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.Equal(Expected, diagnostic.GetMessage(CultureInfo.InvariantCulture));
            _ = kind;
        }
    }
}
