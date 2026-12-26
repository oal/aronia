namespace Aronia.Generators.Tests;

/// <summary>The generated computation says which getters threw, and no other (#704).</summary>
public sealed class ComputedFailureTests
{
    [Fact]
    public void Only_the_getters_that_threw_are_named()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System;
            using System.Text.Json.Nodes;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;

            [Entry("sample")] public sealed partial record Sample : IEntry
            {
                [Title] public required string Heading { get; init; }
                public int PackSize { get; init; }
                [Computed] public int Length => Heading.Length;
                [Computed] public int PerPack => Heading.Length / PackSize;
                [Computed] public string Upper => Heading.ToUpperInvariant();
                [Computed] public int Twice => PerPack * 2;
            }

            public static class Probe
            {
                public static string Run()
                {
                    var info = SampleModel.Model.Find<Sample>()!;
                    var good = info.Compute(new JsonObject { ["heading"] = "ab", ["packSize"] = 1 })!.ToJsonString();
                    try
                    {
                        info.Compute(new JsonObject { ["heading"] = "ab", ["packSize"] = 0 });
                        return good;
                    }
                    catch (Exception ex)
                    {
                        return good + " " + ex.GetType().Name + " " + string.Join(",", Aronia.Serialization.ComputedFailure.Fields(ex));
                    }
                }
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        using var stream = new MemoryStream();
        Assert.True(run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success);
        var assembly = System.Reflection.Assembly.Load(stream.ToArray());
        var result = (string)assembly.GetType("Sample.Model.Probe")!.GetMethod("Run")!.Invoke(null, null)!;

        Assert.Equal("""{"length":2,"perPack":2,"upper":"AB","twice":4} DivideByZeroException perPack,twice""", result);
    }
}
