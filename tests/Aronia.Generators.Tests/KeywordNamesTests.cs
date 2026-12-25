namespace Aronia.Generators.Tests;

/// <summary>
/// Model names that are C# keywords (#707): generated code writes them with <c>@</c>, while manifest,
/// GraphQL and the names of files and generated members stay unescaped.
/// </summary>
public sealed class KeywordNamesTests
{
    private const string Declarations = """
        public sealed partial class @record : IContentModel;

        [Site("main", "en")]
        public sealed partial class @struct : ISite;

        public enum @object
        {
            @class = 1,
            @event = 2,
        }

        public sealed record @class
        {
            public string? @event { get; init; }
        }

        [Component("interface")]
        public sealed partial record @interface : IComponent
        {
            public string? @value { get; init; }
        }

        [Entry("event")]
        public sealed partial record @event : IEntry
        {
            [Title] public required string @class { get; init; }
            public @object Kind { get; init; } = @object.@class;
            public @class? Meta { get; init; }
            public @class Extra { get; init; } = new();
            public Components<@interface> Sections { get; init; } = [];
            public string? @field { get; init; }
            public string? @value { get; init; }
            [Visibility(Visibility.Nobody)] public string? @namespace { get; init; }
            [Computed, Visibility(Visibility.Nobody)] public partial string? @record { get; }
            private string? Computerecord() => null;
        }

        public static class Probe
        {
            public static string Run()
            {
                var entry = new @event
                {
                    @class = "Hi",
                    Kind = @object.@event,
                    Meta = new @class { @event = "Meta" },
                    Sections = [new(new @interface { @value = "V" }, "k1")],
                    @field = "F",
                    @value = "Val",
                    @namespace = "Hidden",
                };
                var info = @record.Model.Find<@event>()!;
                var json = info.ToFields(entry);
                var back = info.FromFields(json);
                return (back == entry ? "equal " : "different ") + json.ToJsonString();
            }
        }
        """;

    private static string Source(string ns) => $$"""
        using System;
        using Aronia;
        {{ns}}
        {{Declarations}}
        """;

    private static string ManifestJson(string source)
    {
        const string start = "public const string ManifestJson = \"\"\"\"\n";
        var at = source.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return source[at..source.IndexOf("\"\"\"\";", at, StringComparison.Ordinal)];
    }

    private static string GraphQlSdl(string source)
    {
        const string start = "public const string Sdl = \"\"\"\"\"\n";
        var at = source.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return source[at..source.IndexOf("\"\"\"\"\";", at, StringComparison.Ordinal)];
    }

    [Theory]
    [InlineData("", "Probe", "event.Computed.g.cs")]
    [InlineData("namespace Shop.@class;", "Shop.class.Probe", "Shop.class.event.Computed.g.cs")]
    public void Keyword_names_compile_and_round_trip(string ns, string probeName, string computedHint)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Source(ns));

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal(5, run.HintNames.Count);
        Assert.Contains("aronia.graphql.g.cs", run.HintNames);
        Assert.Contains("aronia.schema.g.cs", run.HintNames);
        Assert.Contains("record.Model.g.cs", run.HintNames);
        Assert.Contains("struct.Site.g.cs", run.HintNames);
        Assert.Contains(computedHint, run.HintNames);
        Assert.DoesNotContain(run.HintNames, h => h.Contains('@', StringComparison.Ordinal));

        var manifest = ManifestJson(run.Source("aronia.schema.g.cs"));
        Assert.DoesNotContain("@", manifest, StringComparison.Ordinal);
        Assert.Contains("\"name\": \"event\",", manifest, StringComparison.Ordinal);
        Assert.Contains("\"name\": \"interface\",", manifest, StringComparison.Ordinal);
        Assert.Contains("\"name\": \"class\",", manifest, StringComparison.Ordinal);
        Assert.Contains("\"name\": \"object\",", manifest, StringComparison.Ordinal);
        Assert.Contains("\"values\": [\"class\", \"event\"]", manifest, StringComparison.Ordinal);
        Assert.Contains("\"key\": \"field\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"key\": \"value\"", manifest, StringComparison.Ordinal);

        var sdl = GraphQlSdl(run.Source("aronia.graphql.g.cs"));
        Assert.DoesNotContain("@class", sdl, StringComparison.Ordinal);
        Assert.DoesNotContain("@object", sdl, StringComparison.Ordinal);
        Assert.DoesNotContain("@event", sdl, StringComparison.Ordinal);
        Assert.DoesNotContain("@record", sdl, StringComparison.Ordinal);
        Assert.DoesNotContain("@interface", sdl, StringComparison.Ordinal);
        Assert.Contains("type Event implements Entry", sdl, StringComparison.Ordinal);
        Assert.Contains("type class", sdl, StringComparison.Ordinal);
        Assert.Contains("enum object", sdl, StringComparison.Ordinal);
        Assert.Contains("type Interface", sdl, StringComparison.Ordinal);

        var model = run.Source("record.Model.g.cs");
        Assert.Contains("partial class @record", model, StringComparison.Ordinal);
        Assert.Contains("eventInfo", model, StringComparison.Ordinal);
        Assert.Contains("string objectToKey", model, StringComparison.Ordinal);
        Assert.Contains("classToFields", model, StringComparison.Ordinal);
        Assert.Contains("interfaceToFields", model, StringComparison.Ordinal);
        Assert.DoesNotContain("@eventInfo", model, StringComparison.Ordinal);
        Assert.DoesNotContain("@objectToKey", model, StringComparison.Ordinal);
        Assert.DoesNotContain("@classToFields", model, StringComparison.Ordinal);
        Assert.DoesNotContain("@interfaceToFields", model, StringComparison.Ordinal);
        Assert.Contains("global::", model, StringComparison.Ordinal);

        var computed = run.Source(computedHint);
        Assert.Contains("partial record @event : global::Aronia.Serialization.IComputedAccess", computed, StringComparison.Ordinal);
        Assert.Contains("public partial string? @record =>", computed, StringComparison.Ordinal);

        using var stream = new MemoryStream();
        var emit = run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        var assembly = System.Reflection.Assembly.Load(stream.ToArray());
        var result = (string)assembly.GetType(probeName)!.GetMethod("Run")!.Invoke(null, null)!;
        Assert.StartsWith("equal ", result, StringComparison.Ordinal);
        Assert.Contains("\"class\":\"Hi\"", result, StringComparison.Ordinal);
        Assert.Contains("\"kind\":\"event\"", result, StringComparison.Ordinal);
        Assert.Contains("\"meta\":{\"event\":\"Meta\"}", result, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"interface\"", result, StringComparison.Ordinal);
        Assert.Contains("\"field\":\"F\"", result, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"Val\"", result, StringComparison.Ordinal);
        Assert.Contains("\"namespace\":\"Hidden\"", result, StringComparison.Ordinal);
        Assert.Contains("\"extra\":{\"event\":null}", result, StringComparison.Ordinal);
    }
}
