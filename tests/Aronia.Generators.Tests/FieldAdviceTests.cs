using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// Advice in the model diagnostics has to work for every field kind it names: a corrected model that follows it builds.
/// </summary>
public sealed class FieldAdviceTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """;

    private const string SharedTypes = """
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

    public static IEnumerable<object[]> ListKinds()
    {
        yield return ["objects", "IReadOnlyList<Setting>", "[new Setting { On = true }]"];
        yield return ["refs", "Refs<Target>", "[new Ref<Target>(Guid.Empty)]"];
        yield return ["components", "Components<Note>", "[new Component<Note>(new Note())]"];
    }

    private static string Package(string type, string initializer) => $$"""
        using System;
        using System.Collections.Generic;
        using Aronia;
        [assembly: ContentPackage("pkg")]
        namespace Sample.Package;
        public sealed record Setting { public bool On { get; init; } }
        [Component("pkgNote")] public sealed record Note : IComponent { public string? Text { get; init; } }
        [Entry("pkgOther")] public sealed record Other : IEntry { [Title] public string Name { get; init; } = ""; }
        [Entry("pkgEntry")]
        public sealed partial record Entry : IEntry
        {
            [Title] public string Name { get; init; } = "";
            public {{type}} Value { get; init; } = {{initializer}};
        }
        """;

    [Theory]
    [MemberData(nameof(ListKinds))]
    public void A_package_list_initializer_asks_only_for_an_empty_list_and_takes_it(string kind, string type, string nonEmpty)
    {
        _ = nonEmpty;
        var initializer = kind switch
        {
            "objects" => "new Setting[] { }",
            "refs" => "Refs<Other>.Empty",
            _ => "Components<Note>.Empty",
        };
        var bad = GeneratorHarness.RunGenerator(new ModelGenerator(), Package(type.Replace("Target", "Other"), initializer));
        var diagnostic = Assert.Single(bad.GeneratorDiagnostics, d => d.Id == "ARN0044");
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("= []", message, StringComparison.Ordinal);
        Assert.DoesNotContain("[Default", message, StringComparison.Ordinal);

        var fixedRun = GeneratorHarness.RunGenerator(new ModelGenerator(), Package(type.Replace("Target", "Other"), "[]"));
        Assert.Empty(fixedRun.GeneratorDiagnostics);
        Assert.Empty(fixedRun.CompileErrors);
    }

    [Fact]
    public void A_package_list_of_strings_keeps_its_initializer_message_and_takes_an_empty_list()
    {
        var bad = GeneratorHarness.RunGenerator(new ModelGenerator(), Package("IReadOnlyList<string>", "new string[] { }"));
        var diagnostic = Assert.Single(bad.GeneratorDiagnostics, d => d.Id == "ARN0044");
        Assert.Contains("or the constants [Default] names", diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var fixedRun = GeneratorHarness.RunGenerator(new ModelGenerator(), Package("IReadOnlyList<string>", "[]"));
        Assert.Empty(fixedRun.GeneratorDiagnostics);
        Assert.Empty(fixedRun.CompileErrors);
    }

    [Theory]
    [MemberData(nameof(ListKinds))]
    public void An_override_with_its_own_getter_is_refused_for_every_list_kind(string kind, string type, string nonEmpty)
    {
        _ = kind;
        string Source(string body) => $$"""
            {{SharedTypes}}
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public virtual {{type}} X { get; init; } = [];
            }
            [Entry("bad")] public sealed partial record Bad : BaseThing, IEntry
            {
                {{body}}
            }
            """;

        var field = Run(Source($$"""
            private {{type}} _x = {{nonEmpty}};
            public override {{type}} X { get => _x; init => _x = value; }
            """));
        var fieldDiagnostic = Assert.Single(field.GeneratorDiagnostics, d => d.Id == "ARN0045");
        var fieldMessage = fieldDiagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("auto-property", fieldMessage, StringComparison.Ordinal);
        Assert.Contains("'= []'", fieldMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("add [Default", fieldMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("[Default(…)]", fieldMessage, StringComparison.Ordinal);

        var fixedAuto = Run(Source($"public override {type} X {{ get; init; }} = [];"));
        Assert.Empty(fixedAuto.GeneratorDiagnostics);
        Assert.Empty(fixedAuto.CompileErrors);
        Assert.Contains("\"default\": []", fixedAuto.Source("aronia.schema.g.cs"), StringComparison.Ordinal);

        var inline = Run(Source($"public override {type} X {{ get => {nonEmpty}; init {{ }} }}"));
        var inlineDiagnostic = Assert.Single(inline.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("auto-property", inlineDiagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var fixedBase = Run(Source($"public override {type} X {{ get => base.X; init => base.X = value; }}"));
        Assert.Empty(fixedBase.GeneratorDiagnostics);
        Assert.Empty(fixedBase.CompileErrors);
        Assert.Contains("\"default\": []", fixedBase.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ListKinds))]
    public void Overrides_that_keep_the_base_value_still_build(string kind, string type, string nonEmpty)
    {
        _ = kind;
        _ = nonEmpty;
        foreach (var body in new[]
        {
            $"public override {type} X {{ get; init; }} = [];",
            $"public override {type} X {{ get => base.X; init => base.X = value; }}",
            $"public override {type} X {{ get => base.X!; init => base.X = value; }}",
            $"public override {type} X {{ get => ((base.X))!; init => base.X = value; }}",
            $"public override {type} X {{ get => (base.X!); init => base.X = value; }}",
            $"public override {type} X {{ get => ((base.X)!); init => base.X = value; }}",
            $"public override {type} X {{ get => field; init => field = value; }} = [];",
            $"public override {type} X {{ get => field!; init => field = value; }} = [];",
        })
        {
            var run = Run($$"""
                {{SharedTypes}}
                public abstract record BaseThing
                {
                    [Title] public string? Name { get; init; }
                    public virtual {{type}} X { get; init; } = [];
                }
                [Entry("leaf")] public sealed partial record Leaf : BaseThing, IEntry
                {
                    {{body}}
                }
                """);
            Assert.Empty(run.GeneratorDiagnostics);
            Assert.Empty(run.CompileErrors);
            Assert.Contains("\"default\": []", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(ListKinds))]
    public void An_override_of_an_abstract_base_property_is_not_told_to_return_base(string kind, string type, string nonEmpty)
    {
        _ = kind;
        string Source(string body) => $$"""
            {{SharedTypes}}
            public abstract record BaseThing
            {
                [Title] public string? Name { get; init; }
                public abstract {{type}} X { get; init; }
            }
            [Entry("leaf")] public sealed partial record Leaf : BaseThing, IEntry
            {
                {{body}}
            }
            """;

        var bad = Run(Source($$"""
            private {{type}} _x = {{nonEmpty}};
            public override {{type}} X { get => _x; init => _x = value; }
            """));
        var diagnostic = Assert.Single(bad.GeneratorDiagnostics, d => d.Id == "ARN0045");
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("auto-property", message, StringComparison.Ordinal);
        Assert.Contains("'= []'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("return base.X", message, StringComparison.Ordinal);

        var fixedRun = Run(Source($"public override {type} X {{ get; init; }} = [];"));
        Assert.Empty(fixedRun.GeneratorDiagnostics);
        Assert.Empty(fixedRun.CompileErrors);
    }

    [Theory]
    [MemberData(nameof(ListKinds))]
    public void An_abstract_property_further_up_the_chain_is_not_told_to_return_base(string kind, string type, string nonEmpty)
    {
        _ = kind;
        var run = Run($$"""
            {{SharedTypes}}
            public abstract record Root
            {
                [Title] public string? Name { get; init; }
                public abstract {{type}} X { get; init; }
            }
            public abstract record Middle : Root
            {
                public override {{type}} X { get; init; } = [];
            }
            [Entry("leaf")] public sealed partial record Leaf : Middle, IEntry
            {
                private {{type}} _x = {{nonEmpty}};
                public override {{type}} X { get => _x; init => _x = value; }
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.DoesNotContain("return base.X", diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ListKinds))]
    public void An_implemented_interface_member_is_not_told_to_return_base(string kind, string type, string nonEmpty)
    {
        _ = kind;
        string Source(string body) => $$"""
            {{SharedTypes}}
            public interface IHasX { {{type}} X { get; } }
            [Entry("leaf")] public sealed partial record Leaf : IEntry, IHasX
            {
                [Title] public string? Name { get; init; }
                {{body}}
            }
            """;

        var bad = Run(Source($$"""
            private {{type}} _x = {{nonEmpty}};
            public {{type}} X { get => _x; init => _x = value; }
            """));
        var diagnostic = Assert.Single(bad.GeneratorDiagnostics, d => d.Id == "ARN0012");
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("auto-property", message, StringComparison.Ordinal);
        Assert.DoesNotContain("return base.X", message, StringComparison.Ordinal);

        var fixedRun = Run(Source($"public {type} X {{ get; init; }} = [];"));
        Assert.Empty(fixedRun.GeneratorDiagnostics);
        Assert.Empty(fixedRun.CompileErrors);
    }

    [Theory]
    [MemberData(nameof(ListKinds))]
    public void A_getter_body_without_an_initializer_asks_for_an_auto_property(string kind, string type, string nonEmpty)
    {
        _ = kind;
        string Source(string property) => $$"""
            {{SharedTypes}}
            [Entry("thing")]
            public sealed partial record Thing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                {{property}}
            }
            """;

        var bad = Run(Source($"public {type} X {{ get => {nonEmpty}; init {{ }} }}"));
        var diagnostic = Assert.Single(bad.GeneratorDiagnostics, d => d.Id == "ARN0012");
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("auto-property", message, StringComparison.Ordinal);
        Assert.Contains("'= []'", message, StringComparison.Ordinal);

        var fixedRun = Run(Source($"public {type} X {{ get; init; }} = [];"));
        Assert.Empty(fixedRun.GeneratorDiagnostics);
        Assert.Empty(fixedRun.CompileErrors);
    }

    [Theory]
    [InlineData("RichText", "Body", "Default(\"x\")", "RichText.Empty")]
    [InlineData("DateOnly", "Day", "Default(\"2020-01-01\")", "this field kind has no [Default]")]
    [InlineData("TimeOnly", "Time", "Default(\"12:00\")", "this field kind has no [Default]")]
    [InlineData("DateTimeOffset", "At", "Default(\"2020-01-01T00:00:00Z\")", "this field kind has no [Default]")]
    [InlineData("GeoPoint", "Where", "Default(\"x\")", "this field kind has no [Default]")]
    [InlineData("System.Text.Json.JsonElement", "Extra", "Default(\"x\")", "this field kind has no [Default]")]
    [InlineData("Link", "Link", "Default(\"x\")", "this field kind has no [Default]")]
    [InlineData("Setting", "Meta", "Default(1)", "plain objects start from their own fields' defaults")]
    [InlineData("Ref<Target>", "Other", "Default(\"x\")", "no constant default to give")]
    [InlineData("Component<Note>", "Note", "Default(\"x\")", "no constant default to give")]
    [InlineData("IReadOnlyList<DateOnly>", "Dates", "Default(\"2020-01-01\")", "this field kind has no [Default]")]
    public void A_positional_parameter_whose_kind_cannot_take_Default_keeps_the_kinds_message(string type, string name, string attribute, string expected)
    {
        var run = Run($$"""
            {{SharedTypes}}
            [Entry("thing")]
            public sealed partial record Thing([property: {{attribute}}] {{type}} {{name}}) : IEntry
            {
                public Thing() : this(default({{type}})) { }
                [Title] public string? Name { get; init; }
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.DoesNotContain("positional parameter", message, StringComparison.Ordinal);
        Assert.DoesNotContain("ordinary property", message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ListKinds))]
    public void A_positional_list_with_Default_keeps_the_positional_advice_and_takes_an_ordinary_property(string kind, string type, string nonEmpty)
    {
        _ = kind;
        _ = nonEmpty;
        var bad = Run($$"""
            {{SharedTypes}}
            [Entry("thing")]
            public sealed partial record Thing([property: Default(1)] {{type}} X) : IEntry
            {
                public Thing() : this([]) { }
                [Title] public string? Name { get; init; }
            }
            """);
        var diagnostic = Assert.Single(bad.GeneratorDiagnostics, d => d.Id == "ARN0045");
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("positional parameter", message, StringComparison.Ordinal);
        Assert.Contains("ordinary property", message, StringComparison.Ordinal);
        Assert.Contains("'= []'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("positional list", message, StringComparison.Ordinal);
        Assert.DoesNotContain("starts empty", message, StringComparison.Ordinal);
        Assert.DoesNotContain("matching [Default", message, StringComparison.Ordinal);

        var fixedRun = Run($$"""
            {{SharedTypes}}
            [Entry("thing")]
            public sealed partial record Thing : IEntry
            {
                [Title] public string? Name { get; init; }
                public {{type}} X { get; init; } = [];
            }
            """);
        Assert.Empty(fixedRun.GeneratorDiagnostics);
        Assert.Empty(fixedRun.CompileErrors);
    }
}
