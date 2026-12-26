using System.Reflection;
using Aronia.Razor;
using Aronia.Razor.Tests.Site;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Aronia.Razor.Tests;

/// <summary>Compiles a small assembly of component views at test time, as a package ships one.</summary>
internal static class TestPackage
{
    private static int s_next;
    private static readonly Lazy<IReadOnlyList<MetadataReference>> s_references = new(() =>
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).ToList();
        paths.Add(typeof(ComponentView<>).Assembly.Location);
        paths.Add(typeof(Quote).Assembly.Location);
        paths.Add(typeof(ComponentBase).Assembly.Location);
        paths.Add(typeof(RenderTreeBuilder).Assembly.Location);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!assembly.IsDynamic && assembly.Location is { Length: > 0 } location)
            {
                paths.Add(location);
            }
        }
        return [.. paths.Distinct().Where(File.Exists).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
    });

    public static Assembly Compile(string name, params string[] sources)
    {
        var assemblyName = $"{name}.{Interlocked.Increment(ref s_next)}";
        var compilation = CSharpCompilation.Create(
            assemblyName,
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, new CSharpParseOptions(LanguageVersion.Preview), path: $"{name}{i}.cs")),
            s_references.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        using var dll = new MemoryStream();
        var emitted = compilation.Emit(dll);
        if (!emitted.Success)
        {
            throw new InvalidOperationException($"Couldn't compile {name}: {string.Join("\n", emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))}");
        }
        return Assembly.Load(dll.ToArray());
    }

    public static string View(string name, string model, string markup, string attributes = "") => $$"""
        using Aronia.Razor;
        using Aronia.Reading;
        using Aronia.Razor.Tests.Site;
        using Microsoft.AspNetCore.Components;
        using Microsoft.AspNetCore.Components.Rendering;

        {{attributes}}
        public sealed class {{name}} : ComponentView<{{model}}>
        {
            protected override void BuildRenderTree(RenderTreeBuilder builder)
            {
                builder.OpenElement(0, "div");
                builder.AddAttribute(1, "class", "{{markup}}");
                builder.AddContent(2, typeof({{name}}).FullName);
                builder.CloseElement();
            }
        }
        """;

    public static string Page(string name, string page) => $$"""
        using Aronia.Razor;
        using Aronia.Razor.Tests.Site;
        using Microsoft.AspNetCore.Components.Rendering;

        public sealed class {{name}} : PageTemplate<{{page}}>
        {
            protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, "Package page");
        }
        """;
}
