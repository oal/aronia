using Aronia.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Aronia.Generators.Tests;

/// <summary>
/// CSharpNames.FullName writes the name Roslyn displays and escapes the identifiers Roslyn leaves alone (#707).
/// </summary>
public sealed class CSharpNamesTests
{
    private const string NamespacedSource = """
        using System.Collections.Generic;
        namespace Shop.Model;

        public abstract record Box<T>
        {
            public enum Kind { A, B }
            public record Inner<U> { }
        }

        public class Outer<T>
        {
            public class Inner { }
        }

        public sealed record Holder
        {
            public int Int { get; init; }
            public string? Text { get; init; }
            public int? NullableInt { get; init; }
            public Box<int>.Kind Nested { get; init; }
            public Box<int>.Kind? NullableNested { get; init; }
            public Box<int>.Inner<string> NestedGeneric { get; init; }
            public Outer<string>.Inner NestedClass { get; init; }
            public int[] Array { get; init; }
            public int[,] Matrix { get; init; }
            public int[][] Jagged { get; init; }
            public int[][,] JaggedMixed { get; init; }
            public (int First, string Second) Tuple { get; init; }
            public (int First, (string Second, bool Third) NestedTuple) NestedTupleField { get; init; }
            public nint NativeInt { get; init; }
            public nuint NativeUInt { get; init; }
            public dynamic Dynamic { get; init; }
            public Missing Missing { get; init; }
            public List<int?> ListOfNullable { get; init; }
            public Dictionary<Box<int>.Kind, int[]> Dictionary { get; init; }
            public Holder? Self { get; init; }
        }

        public sealed record Generic<T>
        {
            public T Value { get; init; }
        }
        """;

    private const string GlobalSource = """
        public sealed record GlobalType
        {
            public int Value { get; init; }
        }
        """;

    [Fact]
    public void Full_name_is_Roslyns_fully_qualified_display_name_when_no_name_is_a_keyword()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Model",
            [
                CSharpSyntaxTree.ParseText(NamespacedSource, parseOptions, cancellationToken: cancellationToken),
                CSharpSyntaxTree.ParseText(GlobalSource, parseOptions, cancellationToken: cancellationToken),
            ],
            GeneratorHarness.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var holder = compilation.GetTypeByMetadataName("Shop.Model.Holder")!;
        var generic = compilation.GetTypeByMetadataName("Shop.Model.Generic`1")!;
        var global = compilation.GetTypeByMetadataName("GlobalType")!;
        var symbols = new List<(string Label, ITypeSymbol Type)>
        {
            ("GlobalType", global),
            ("Generic<T>.T", generic.TypeParameters[0]),
            ("void", compilation.GetSpecialType(SpecialType.System_Void)),
            ("object", compilation.GetSpecialType(SpecialType.System_Object)),
        };
        symbols.AddRange(holder.GetMembers().OfType<IPropertySymbol>().Select(p => (p.Name, (ITypeSymbol)p.Type)));
        foreach (var label in new[] { "Int", "Text", "NullableInt", "Nested", "NullableNested", "NestedGeneric", "NestedClass", "Array", "Matrix", "Jagged", "JaggedMixed", "Tuple", "NestedTupleField", "NativeInt", "NativeUInt", "Dynamic", "Missing", "ListOfNullable", "Dictionary", "Self" })
        {
            Assert.Contains(symbols, s => s.Label == label);
        }

        foreach (var (label, type) in symbols)
        {
            foreach (var (includeNullable, format) in new[]
            {
                (false, SymbolDisplayFormat.FullyQualifiedFormat),
                (true, SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier)),
            })
            {
                var expected = type.ToDisplayString(format);
                var actual = CSharpNames.FullName(type, includeNullable);
                Assert.True(expected == actual, $"{label} (nullable modifier: {includeNullable}): expected '{expected}', got '{actual}'");
            }
        }
    }

    [Fact]
    public void An_enum_nested_in_a_generic_class_compiles_as_a_field_a_nullable_and_a_guarded_computed_property()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;

            public abstract record Box<T>
            {
                public enum Kind { A, B }
            }

            [Entry("sample")]
            public sealed partial record Sample : IEntry
            {
                [Title] public required string Heading { get; init; }
                public Box<int>.Kind Kind { get; init; }
                public Box<int>.Kind? MaybeKind { get; init; }
                [Computed, Visibility(Visibility.Nobody)] public partial Box<int>.Kind? Secret { get; }
                private Box<int>.Kind? ComputeSecret() => MaybeKind;
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var model = run.Source("SampleModel.Model.g.cs");
        Assert.Contains("global::Sample.Model.Box<int>.Kind", model, StringComparison.Ordinal);
        var computed = run.Source("Sample.Model.Sample.Computed.g.cs");
        Assert.Contains("public partial global::Sample.Model.Box<int>.Kind? Secret =>", computed, StringComparison.Ordinal);
    }
}
