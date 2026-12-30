using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Aronia.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Aronia.Razor.Analyzers;

/// <summary>
/// Checks a project that renders a site with Aronia.Razor (docs/spec/04-schema.md#analyzer-diagnostics): every page type has a
/// template and every component type a component view, and every <c>[Include]</c> names a reference. The rules for a path are
/// those <c>SiteReaders.Check</c> applies when the host starts.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SiteAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "Aronia.Razor";

    /// <summary>How many references deep an include may go, as in the Query API.</summary>
    private const int MaxDepth = 3;

    public static readonly DiagnosticDescriptor NotRendered = new(
        "ARN0034", "Nothing renders a type of the model",
        "No {0} renders '{1}': {2}. Add a Razor component with '@inherits {3}<{1}>', or name the type in [assembly: WithoutView(typeof({1}))].",
        Category, DiagnosticSeverity.Warning, true, customTags: WellKnownDiagnosticTags.CompilationEnd);

    public static readonly DiagnosticDescriptor BadInclude = new(
        "ARN0035", "An include names no reference", "[Include({0})] on '{1}' doesn't work: {2}",
        Category, DiagnosticSeverity.Error, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(NotRendered, BadInclude);

    public override void Initialize(AnalysisContext context)
    {
        // Razor components are generated code.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var template = start.Compilation.GetTypeByMetadataName("Aronia.Razor.PageTemplate`1");
            var view = start.Compilation.GetTypeByMetadataName("Aronia.Razor.ComponentView`1");
            if (template is null || view is null)
            {
                return;
            }
            var model = new Lazy<ModelTypes>(() => new ModelTypes(start.Compilation));
            start.RegisterSymbolAction(symbol => CheckIncludes(symbol, template, view, model), SymbolKind.NamedType);
            start.RegisterCompilationEndAction(end => CheckRendered(end, template, view, model.Value));
        });
    }

    private static void CheckIncludes(SymbolAnalysisContext context, INamedTypeSymbol template, INamedTypeSymbol view, Lazy<ModelTypes> model)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (RenderedBy(type, template) is not { } rendered && (rendered = RenderedBy(type, view)) is null)
        {
            return;
        }
        foreach (var include in type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.Reading.IncludeAttribute"))
        {
            if (include.ConstructorArguments.Length != 1 || include.ConstructorArguments[0] is not { Kind: TypedConstantKind.Array, IsNull: false } argument)
            {
                continue;
            }
            var path = argument.Values.Select(v => v.Value as string ?? "").ToArray();
            if (model.Value.Having(rendered).Select(t => model.Value.Follow(t, path, 0, 0)).FirstOrDefault(p => p is not null) is { } problem)
            {
                context.ReportDiagnostic(Diagnostic.Create(BadInclude, include.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? type.Locations.FirstOrDefault(),
                    string.Join(", ", path.Select(p => SymbolDisplay.FormatLiteral(p, true))), type.Name, problem));
            }
        }
    }

    private static void CheckRendered(CompilationAnalysisContext context, INamedTypeSymbol template, INamedTypeSymbol view, ModelTypes model)
    {
        var own = Types(context.Compilation.Assembly.GlobalNamespace).Where(t => !t.IsAbstract).ToList();
        if (!own.Any(t => RenderedBy(t, template) is not null || IsSitePage(t)))
        {
            // A library of component views, or a project with no site in it.
            return;
        }
        var all = own.Concat(References(context.Compilation, "Aronia.Razor").SelectMany(a => Types(a.GlobalNamespace)).Where(t => !t.IsAbstract)).ToList();
        var without = new HashSet<ITypeSymbol>(References(context.Compilation, "Aronia.Razor").Append(context.Compilation.Assembly).SelectMany(a => a.GetAttributes())
            .Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.Razor.WithoutViewAttribute" && a.ConstructorArguments.Length == 1 && a.ConstructorArguments[0].Kind == TypedConstantKind.Array)
            .SelectMany(a => a.ConstructorArguments[0].Values).Select(v => v.Value).OfType<ITypeSymbol>(), SymbolEqualityComparer.Default);
        Report(template, "Aronia.PageAttribute", "template", "its pages can't be shown", "PageTemplate");
        Report(view, "Aronia.ComponentAttribute", "component view", "pages leave its components out", "ComponentView");

        void Report(INamedTypeSymbol renderer, string attribute, string what, string consequence, string name)
        {
            var rendered = all.Select(t => RenderedBy(t, renderer)).OfType<ITypeSymbol>().ToList();
            foreach (var type in model.Types.Where(t => !t.ContainingAssembly.Name.Equals("Aronia.Abstractions", StringComparison.Ordinal) && Has(t, attribute) && !without.Contains(t))
                .Where(t => !rendered.Any(r => ModelTypes.Is(t, r))).OrderBy(t => t.Name, StringComparer.Ordinal))
            {
                var location = type.Locations.FirstOrDefault(l => l.IsInSource && l.SourceTree is { } tree && context.Compilation.ContainsSyntaxTree(tree)) ?? Location.None;
                context.ReportDiagnostic(Diagnostic.Create(NotRendered, location, what, type.Name, consequence, name));
            }
        }
    }

    /// <summary>Whether a class is a site's 404 or error page, which a site has before it has a template.</summary>
    private static bool IsSitePage(INamedTypeSymbol type)
    {
        for (var at = type.BaseType; at is not null; at = at.BaseType)
        {
            if (at.ToDisplayString() is "Aronia.Razor.NotFoundTemplate" or "Aronia.Razor.ErrorTemplate")
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The <c>T</c> of the <c>PageTemplate&lt;T&gt;</c> or <c>ComponentView&lt;T&gt;</c> a class inherits.</summary>
    private static ITypeSymbol? RenderedBy(INamedTypeSymbol type, INamedTypeSymbol renderer)
    {
        for (var at = type.BaseType; at is not null; at = at.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(at.OriginalDefinition, renderer))
            {
                return at.TypeArguments[0] is { TypeKind: not (TypeKind.Error or TypeKind.TypeParameter) } argument ? argument : null;
            }
        }
        return null;
    }

    private static bool Has(ISymbol symbol, string attribute) => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attribute);

    /// <summary>The compilation's references that use an assembly themselves.</summary>
    private static IEnumerable<IAssemblySymbol> References(Compilation compilation, string use) =>
        compilation.SourceModule.ReferencedAssemblySymbols.Where(a => a.Modules.Any(m => m.ReferencedAssemblies.Any(r => r.Name == use)));

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamespaceSymbol inner)
            {
                foreach (var type in Types(inner))
                {
                    yield return type;
                }
            }
            else if (member is INamedTypeSymbol type)
            {
                yield return type;
                foreach (var nested in Types(type))
                {
                    yield return nested;
                }
            }
        }
    }

    /// <summary>The content and component types the project can see, and what their properties are.</summary>
    private sealed class ModelTypes
    {
        private static readonly string[] Kinds = { "Aronia.PageAttribute", "Aronia.EntryAttribute", "Aronia.ComponentAttribute", "Aronia.AssetAttribute" };

        public ModelTypes(Compilation compilation)
        {
            var assemblies = References(compilation, "Aronia.Abstractions").Concat(compilation.SourceModule.ReferencedAssemblySymbols.Where(a => a.Name == "Aronia.Abstractions"))
                .Append(compilation.Assembly).ToList();
            var excluded = ExcludedTypes(assemblies);
            Types = assemblies.SelectMany(a => SiteAnalyzer.Types(a.GlobalNamespace))
                .Where(t => t is { IsAbstract: false, TypeKind: TypeKind.Class } && t.GetAttributes().Any(a => Kinds.Contains(a.AttributeClass?.ToDisplayString())) && !excluded.Contains(t.OriginalDefinition)).ToList();
        }

        public IReadOnlyList<INamedTypeSymbol> Types { get; }

        /// <summary>The package component types left out by <c>[ContentModel(Except = […])]</c> on a model class, in this or a referenced model assembly.</summary>
        private static HashSet<INamedTypeSymbol> ExcludedTypes(IEnumerable<IAssemblySymbol> assemblies)
        {
            var result = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var type in assemblies.SelectMany(a => SiteAnalyzer.Types(a.GlobalNamespace)))
            {
                foreach (var attribute in type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.ContentModelAttribute"))
                {
                    if (attribute.NamedArguments.FirstOrDefault(a => a.Key == "Except") is { Key: "Except" } except &&
                        except.Value.Kind == TypedConstantKind.Array)
                    {
                        foreach (var value in except.Value.Values)
                        {
                            if (value.Kind == TypedConstantKind.Type && value.Value is INamedTypeSymbol excluded)
                            {
                                result.Add(excluded.OriginalDefinition);
                            }
                        }
                    }
                }
            }
            return result;
        }

        public static bool Is(ITypeSymbol type, ITypeSymbol model)
        {
            for (var at = type; at is not null; at = at.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(at, model))
                {
                    return true;
                }
            }
            return type.AllInterfaces.Contains(model, SymbolEqualityComparer.Default);
        }

        /// <summary>The model's types that are <paramref name="model"/>, or have it when it is an interface.</summary>
        public IEnumerable<INamedTypeSymbol> Having(ITypeSymbol model) => Types.Where(t => Is(t, model));

        /// <summary>Why a path from a type names no reference, or null.</summary>
        public string? Follow(ITypeSymbol type, string[] path, int at, int references)
        {
            if (at >= path.Length)
            {
                return "it names no reference";
            }
            var name = path[at];
            var last = at == path.Length - 1;
            if (PropertyOf(type, name) is not { } property)
            {
                return $"{type.Name} has no property '{name}'";
            }
            var field = property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : property.Type;
            var argument = (field as INamedTypeSymbol)?.TypeArguments.FirstOrDefault();
            switch (field.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None)))
            {
                case "Aronia.Ref<T>" or "Aronia.Refs<T>" when argument is not null:
                    if (references == MaxDepth)
                    {
                        return $"it goes more than {MaxDepth} references deep; read the entry with a query of its own";
                    }
                    return last ? null : Inside(Having(argument).ToList(), references + 1, $"{argument.Name} has no property '{path[at + 1]}'");
                case "Aronia.Component<T>" or "Aronia.Components<T>" or "Aronia.RichText<T>" or "Aronia.RichText":
                    var allowed = FieldDeclarations.EffectiveAttributes(property).Where(a => a.AttributeClass is { IsGenericType: true, Name: "AllowComponentsAttribute" }).SelectMany(a => a.AttributeClass!.TypeArguments).ToList();
                    if (allowed.Count == 0 && argument is not null)
                    {
                        allowed.Add(argument);
                    }
                    if (allowed.Count == 0)
                    {
                        break;
                    }
                    return last ? $"{name} holds components, which are always read whole; name a reference in them, or put the include on the component's view"
                        : Inside(allowed.SelectMany(Having).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).ToList(), references, $"no component {name} allows has a property '{path[at + 1]}'");
                case "Aronia.Asset<T>":
                    return $"{name} is an asset, which carries its file without an include";
                case "Aronia.Link":
                    return $"{name} is a link, which carries its URL and title without an include";
                case "System.Collections.Generic.IReadOnlyList<T>" when argument is INamedTypeSymbol item && IsPlainObject(item):
                    return Object(item);
                default:
                    if (field is INamedTypeSymbol plain && IsPlainObject(plain))
                    {
                        return Object(plain);
                    }
                    break;
            }
            return $"{name} isn't a reference";

            string? Object(ITypeSymbol inner) =>
                last ? $"{name} is a plain object, which is always read whole; name a reference in it" : Follow(inner, path, at + 1, references);

            // Of an interface's types, those that have the property count.
            string? Inside(List<INamedTypeSymbol> targets, int depth, string nobody)
            {
                var having = targets.Where(t => PropertyOf(t, path[at + 1]) is not null).ToList();
                return having.Count == 0 ? nobody : having.Select(t => Follow(t, path, at + 1, depth)).FirstOrDefault(p => p is not null);
            }
        }

        /// <summary>A field by its property's name, or by its key (the name in camelCase).</summary>
        private static IPropertySymbol? PropertyOf(ITypeSymbol type, string name)
        {
            for (var at = type; at is not null && name.Length > 0; at = at.BaseType)
            {
                if (at.GetMembers().OfType<IPropertySymbol>().FirstOrDefault(p => p is { IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public } && Key(p.Name) == Key(name)) is { } property)
                {
                    return property;
                }
            }
            return null;
        }

        private static string Key(string name) => Aronia.Generators.CamelCaseNames.Of(name);

        private static bool IsPlainObject(INamedTypeSymbol type) =>
            type is { TypeKind: TypeKind.Class, IsGenericType: false, SpecialType: SpecialType.None } && type.ContainingNamespace?.ToDisplayString() is { } space &&
            space != "System" && !space.StartsWith("System.", StringComparison.Ordinal) && space != "Aronia";
    }
}
