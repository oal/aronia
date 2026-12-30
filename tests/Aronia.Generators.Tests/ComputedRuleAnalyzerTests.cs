using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Aronia.Generators.Tests;

/// <summary>ARN0041: a computed value whose getter reads a field with a visibility or personal data, and that declares no such rule.</summary>
public sealed class ComputedRuleAnalyzerTests
{
    private static async Task<IReadOnlyList<string>> RunAsync(string members)
    {
        var output = GeneratorHarness.RunGenerator(new ModelGenerator(), $$"""
            using System;
            using System.Linq;
            using System.Collections.Generic;
            using Aronia;
            [assembly: VisibilityGroup("members")]
            namespace Shop;
            public sealed partial class ShopModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public sealed class SeoPermission : IPermission;
            [Entry("person")] public sealed partial record Person : IEntry
            {
                [Title] public string Name { get; init; } = "";
                [PersonalData] public string? Email { get; init; }
                [Visibility("members")] public string? Phone { get; init; }
                [RequiresPermission<SeoPermission>] public string? Seo { get; init; }
                [PersonalData] public int? Age { get; init; }
                public Person? Other() => null;
                {{members}}
            }
            """).Output;
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var found = await output.WithAnalyzers([new ComputedRuleAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
        return [.. found.Select(d => $"{d.Id} {d.Severity} {d.Location.SourceTree?.GetText().ToString(d.Location.SourceSpan)} {string.Join(" ", d.GetMessage(null).Split('\'')[3], d.GetMessage(null).Split('[', ']')[1])}").Order(StringComparer.Ordinal)];
    }

    [Theory]
    [InlineData("[Computed] public string? Line => Email;", "ARN0041 Warning Line Email PersonalData")]
    [InlineData("[Computed] public int Line => this.Phone?.Length ?? 0;", "ARN0041 Warning Line Phone Visibility")]
    [InlineData("[Computed] public string Line { get { var all = new[] { Name, Email }; return string.Join(\" \", all.Where(a => a != Phone)); } }",
        "ARN0041 Warning Line Email PersonalData", "ARN0041 Warning Line Phone Visibility")]
    // One rule doesn't stand for the other.
    [InlineData("[Computed, Visibility(\"members\")] public partial string? Line { get; } private string? ComputeLine() => Email + Phone + Email;", "ARN0041 Warning Line Email PersonalData")]
    // Another value's method, which is past its rule; the property itself is a read like any other.
    [InlineData("[Computed, Visibility(\"members\")] public partial string? Inner { get; } private string? ComputeInner() => Name; [Computed] public string? Line => ComputeInner();", "ARN0041 Warning Line Inner Visibility")]
    // More than whether there is a value, or a value of another kind than bool.
    [InlineData("[Computed] public bool Line => Email != null && Email.Length > 3;", "ARN0041 Warning Line Email PersonalData")]
    [InlineData("[Computed] public bool Line => Email == Name;", "ARN0041 Warning Line Email PersonalData")]
    [InlineData("[Computed] public bool Line => Email is \"x\";", "ARN0041 Warning Line Email PersonalData")]
    [InlineData("[Computed] public string Line => Email is null ? Name : \"\";", "ARN0041 Warning Line Email PersonalData")]
    public async Task Warns_of_a_rule_the_value_doesnt_have(string members, params string[] expected) =>
        Assert.Equal(expected, await RunAsync(members));

    [Fact]
    public async Task A_computed_properties_own_rules_do_not_inherit_its_bases()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System;
            using Aronia;
            namespace Shop;
            public sealed partial class ShopModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public abstract record BasePerson
            {
                [PersonalData] public string? Email { get; init; }
                [Computed, PersonalData] public virtual string? Line => Email;
            }
            [Entry("person")] public sealed partial record Person : BasePerson, IEntry
            {
                [Title] public string Name { get; init; } = "";
                [Computed] public override string? Line => Email;
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var found = await run.Output.WithAnalyzers([new ComputedRuleAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
        var diagnostic = Assert.Single(found);
        Assert.Equal("ARN0041", diagnostic.Id);
        Assert.Contains("'Line'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Email'", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_overridden_field_inherits_the_rules_its_getter_is_checked_against()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System;
            using Aronia;
            namespace Shop;
            public sealed partial class ShopModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public abstract record BasePerson
            {
                [Title] public string? Name { get; init; }
                [PersonalData] public virtual string? Email { get; init; }
                [Visibility(Visibility.SignedIn)] public virtual string? Phone { get; init; }
            }
            [Entry("person")] public sealed partial record Person : BasePerson, IEntry
            {
                public override string? Email { get; init; }
                public override string? Phone { get; init; }
                [Computed] public string? Line => Email;
                [Computed] public int PhoneLength => Phone?.Length ?? 0;
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var found = await run.Output.WithAnalyzers([new ComputedRuleAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
        var messages = found.Select(d => $"{d.Id} {d.Severity} {d.GetMessage(null).Split('\'')[3]} {d.GetMessage(null).Split('[', ']')[1]}").Order(StringComparer.Ordinal);
        Assert.Equal(["ARN0041 Warning Email PersonalData", "ARN0041 Warning Phone Visibility"], messages);
    }

    [Theory]
    [InlineData("[Computed, PersonalData] public string? Line => Email;")]
    [InlineData("[Computed, Visibility(Visibility.Nobody), PersonalData] public partial string? Line { get; } private string? ComputeLine() => Email + Phone;")]
    [InlineData("[Computed] public string Line => Name + nameof(Email);")]
    [InlineData("[Computed] public string? Line => Seo;")]
    // Another entry's, and a property that isn't computed.
    [InlineData("[Computed] public string? Line => Other()?.Email;")]
    [InlineData("public string? Contact() => Email;")]
    [InlineData("[Computed] public bool HasEmail => Email is not null;")]
    [InlineData("[Computed] public bool Reachable => this.Email != null || !(Phone is null) || null == Phone || Age.HasValue;")]
    [InlineData("""
        #pragma warning disable ARN0041
        [Computed] public int Length => Email!.Length;
        #pragma warning restore ARN0041
        """)]
    public async Task Says_nothing_otherwise(string members) => Assert.Empty(await RunAsync(members));
}
