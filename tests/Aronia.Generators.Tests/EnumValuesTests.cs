namespace Aronia.Generators.Tests;

/// <summary>
/// What the generator reads an enum member's numeric value for (#700): duplicate values, the zero default and
/// constant defaults. A <c>ulong</c> enum's values above <see cref="long.MaxValue"/> must not overflow.
/// </summary>
public sealed class EnumValuesTests
{
    private const string Source = """
        using System;
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;

        public enum Big : ulong
        {
            Zero = 0,
            Small = 1,
            Huge = ulong.MaxValue,
            Almost = ulong.MaxValue - 1,
        }

        [Entry("sample")]
        public sealed partial record Sample : IEntry
        {
            [Title] public required string Heading { get; init; }
            public Big Kind { get; init; } = Big.Huge;
            public Big Fallback { get; init; }
        }

        public static class Probe
        {
            public static string Run()
            {
                var sample = new Sample { Heading = "H", Kind = Big.Huge, Fallback = Big.Almost };
                var info = SampleModel.Model.Find<Sample>()!;
                var json = info.ToFields(sample);
                var back = info.FromFields(json);
                var missing = info.FromFields(new System.Text.Json.Nodes.JsonObject { ["heading"] = "M" });
                return (back == sample ? "equal " : "different ") + json.ToJsonString() + " default " + missing.Kind + "/" + missing.Fallback;
            }
        }
        """;

    [Fact]
    public void An_enum_over_ulong_with_a_member_above_long_MaxValue_compiles_and_round_trips()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Source);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"values\": [\"zero\", \"small\", \"huge\", \"almost\"]", manifest, StringComparison.Ordinal);
        Assert.Contains("\"default\": \"huge\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"default\": \"zero\"", manifest, StringComparison.Ordinal);

        using var stream = new MemoryStream();
        var emit = run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        var assembly = System.Reflection.Assembly.Load(stream.ToArray());
        var result = (string)assembly.GetType("Sample.Model.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        Assert.StartsWith("equal ", result, StringComparison.Ordinal);
        Assert.Contains("\"kind\":\"huge\",\"fallback\":\"almost\"", result, StringComparison.Ordinal);
        Assert.EndsWith("default Huge/Zero", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_ulong_members_above_long_MaxValue_with_the_same_value_are_duplicates()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            public enum Big : ulong { First = ulong.MaxValue, Second = ulong.MaxValue }
            [Entry("sample")] public sealed partial record Sample : IEntry { public Big Kind { get; init; } }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0024");
        Assert.Contains("First and Second have the same value", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Starting_content_accepts_a_ulong_enum_member_above_long_MaxValue()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public enum Big : ulong { Small = 1, Huge = ulong.MaxValue }
            [Entry("sample")] public sealed partial record Sample : IEntry
            {
                [Title] public required string Heading { get; init; }
                public Big Kind { get; init; } = Big.Small;
                public static StartingContent<Sample> StartingContent { get; } = StartingContent.For<Sample>().Set(s => s.Kind, Big.Huge);
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Contains("\"kind\": \"huge\"", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }
}
