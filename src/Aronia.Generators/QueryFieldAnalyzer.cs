using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Aronia.Query;

namespace Aronia.Generators;

/// <summary>
/// Checks a typed query's filters, sorts and counts on a field, on a <c>SiteQuery&lt;T&gt;</c> and, after <c>Select</c>, on a
/// <c>SiteQuery&lt;T, TResult&gt;</c> (docs/spec/04-schema.md#analyzers): the field must be
/// <c>[Filterable]</c> (or <c>[Sortable]</c>, not a decimal) and take the operator, as <c>QueryPlan</c> requires when the
/// list is read. For an interface, the types that implement it count: a query fails when a type every site has refuses the
/// field, or every type does (a type with <c>[AllowedIn]</c> is queried only in its sites, which the build doesn't know).
/// A system field named by a constant (<c>Where("parent", id)</c>) must be one the engine keeps, and take the operator.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class QueryFieldAnalyzer : DiagnosticAnalyzer
{
    public static readonly DiagnosticDescriptor FieldRefused = new(
        "ARN0038", "A query filters, sorts or counts on a field the engine refuses", "{0} on '{1}' fails whenever the query is read: {2}",
        "Aronia.Reading", DiagnosticSeverity.Error, true);

    /// <summary>What <c>CountByAsync</c> is here, beside the operators.</summary>
    private const string CountBy = "countBy";

    private static readonly string[] Scalar = { "eq", "ne", "in", "nin", "gt", "gte", "lt", "lte", "exists" };

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(FieldRefused);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var query = start.Compilation.GetTypeByMetadataName("Aronia.Reading.SiteQuery`1");
            if (query is null)
            {
                return;
            }
            var projected = start.Compilation.GetTypeByMetadataName("Aronia.Reading.SiteQuery`2");
            var types = new Lazy<IReadOnlyList<INamedTypeSymbol>>(() => EntryTypes(start.Compilation));
            var allowedPackageTypes = new Lazy<HashSet<INamedTypeSymbol>>(() => ModelAllowedTypes(start.Compilation), isThreadSafe: true);
            start.RegisterOperationAction(operation => Check(operation, query, projected, types, allowedPackageTypes), OperationKind.Invocation);
        });
    }

    private static void Check(OperationAnalysisContext context, INamedTypeSymbol query, INamedTypeSymbol? projected,
        Lazy<IReadOnlyList<INamedTypeSymbol>> model, Lazy<HashSet<INamedTypeSymbol>> modelAllowedTypes)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        var on = method.ContainingType.OriginalDefinition;
        // The first type argument is the queried type on both; the second is what the selector makes.
        if (!(SymbolEqualityComparer.Default.Equals(on, query) || SymbolEqualityComparer.Default.Equals(on, projected)) || method.Parameters.Length == 0 ||
            method.Parameters[0].Type is not INamedTypeSymbol { Name: "Expression" or "String" } ||
            method.ContainingType.TypeArguments[0] is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface } queried)
        {
            return;
        }
        var arguments = invocation.Arguments.Where(a => a.Parameter is not null).ToDictionary(a => a.Parameter!.Ordinal);
        if (!arguments.TryGetValue(0, out var lambda))
        {
            return;
        }
        // A system field is named by its key; only a name the build knows is checked.
        var named = method.Parameters[0].Type.SpecialType == SpecialType.System_String;
        if ((named ? lambda.Value.ConstantValue is { HasValue: true, Value: string { Length: > 0 } constant } ? constant : null : FieldOf(lambda.Syntax)) is not { } field)
        {
            return;
        }
        string? op;
        switch (method.Name)
        {
            case "Where" when method.Parameters.Length == 2:
                op = IsNull(arguments, 1) ? "exists" : "eq";
                break;
            case "Where" when method.Parameters.Length == 3:
                // Is: EqualTo, NotEqualTo, GreaterThan, AtLeast, LessThan, AtMost, StartingWith. A comparison the build
                // doesn't know is only checked for [Filterable].
                var comparison = arguments.TryGetValue(1, out var c) && c.Value.ConstantValue is { HasValue: true, Value: int value } ? value : -1;
                op = comparison is 0 or 1 && IsNull(arguments, 2) ? "exists" : comparison switch
                {
                    0 => "eq", 1 => "ne", 2 => "gt", 3 => "gte", 4 => "lt", 5 => "lte", 6 => "startsWith", _ => null,
                };
                break;
            case "WhereIn":
                op = "in";
                break;
            case "WhereContains":
                op = "contains";
                break;
            case "WhereExists":
                op = "exists";
                break;
            case "CountByAsync":
                op = CountBy;
                break;
            case "OrderBy" or "OrderByDescending":
                op = null;
                break;
            default:
                return;
        }
        var sorting = method.Name.StartsWith("OrderBy", StringComparison.Ordinal);
        var types = model.Value.Where(t => Is(t, queried)).ToList();
        if (types.Count == 0)
        {
            return;
        }
        if (named)
        {
            // A sort takes what the API's does: several keys, each with a sign.
            foreach (var key in sorting ? field.Split(',').Select(k => k.Trim().TrimStart('-', '+')).Where(k => k.Length > 0) : new[] { field })
            {
                // The engine reads a key as a content field first, if any of the types has one: that is the model's to say.
                if (key != "slug" && !types.Any(t => ModelParser.FieldProperties(t).Any(p => Key(p.Name) == key)) && SystemProblem(key, sorting, op, method) is { } system)
                {
                    context.ReportDiagnostic(Diagnostic.Create(FieldRefused, lambda.Syntax.GetLocation(), method.Name, key, system));
                }
            }
            return;
        }
        var problems = types.Select(t => (Type: t, Problem: Problem(t, field, sorting, op))).ToList();
        var allowedPackageTypes = modelAllowedTypes.Value;
        var refused = problems.FirstOrDefault(p => p.Problem is not null && !HasAllowedIn(p.Type, allowedPackageTypes));
        if (refused.Problem is null && problems.All(p => p.Problem is not null))
        {
            refused = problems[0];
        }
        if (refused.Problem is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(FieldRefused, (lambda.Syntax is ArgumentSyntax { Expression: LambdaExpressionSyntax l } ? l.Body : lambda.Syntax).GetLocation(),
                method.Name, Key(field), refused.Problem));
        }
    }

    /// <summary>The name of the property a lambda such as <c>a =&gt; a.Name</c> selects, as <c>PlanValues.KeyOf</c> reads it.</summary>
    private static string? FieldOf(SyntaxNode argument)
    {
        var syntax = argument is ArgumentSyntax a ? a.Expression : argument;
        var (parameter, body) = syntax switch
        {
            SimpleLambdaExpressionSyntax simple => (simple.Parameter.Identifier.ValueText, simple.Body),
            ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 1 } paren => (paren.ParameterList.Parameters[0].Identifier.ValueText, paren.Body),
            _ => (null, null),
        };
        if (body is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax target } member || target.Identifier.ValueText != parameter)
        {
            return null;
        }
        return member.Name.Identifier.ValueText is { Length: > 0 } name ? name : null;
    }

    private static bool IsNull(Dictionary<int, IArgumentOperation> arguments, int ordinal) =>
        arguments.TryGetValue(ordinal, out var argument) && argument.Value.ConstantValue is { HasValue: true, Value: null };

    /// <summary>Why the engine refuses the field of a type, or null.</summary>
    private static string? Problem(INamedTypeSymbol type, string name, bool sorting, string? op)
    {
        if (FieldProperty(type, name) is not { } property)
        {
            return $"{type.Name} has no field '{Key(name)}'";
        }
        if (sorting)
        {
            if (!Has(property, "Aronia.SortableAttribute"))
            {
                return $"it isn't [Sortable] on {type.Name}; mark the field [Sortable]";
            }
            return KindOf(property.Type) == "decimal" ? "a decimal field can't be sorted on" : null;
        }
        if (!Has(property, "Aronia.FilterableAttribute"))
        {
            return $"it isn't [Filterable] on {type.Name}; mark the field [Filterable]";
        }
        if (op is null)
        {
            return null;
        }
        var kind = KindOf(property.Type);
        if (op == CountBy)
        {
            var itemKind = kind == "list" && property.Type is INamedTypeSymbol { TypeArguments: { Length: 1 } items } ? KindOf(items[0]) : null;
            return CountableFields.Contains(true, kind, itemKind) ? null
                : CountableFields.IsListOfPoints(kind, itemKind) ? "a list of points can't be counted by"
                : $"a {kind} field can't be counted by; only {string.Join(", ", CountableFields.Kinds)} fields can";
        }
        var operators = OperatorsOf(kind);
        return operators.Contains(op) ? null
            : $"a {kind} field doesn't take '{op}'" + (operators.Length == 0 ? "" : $"; its operators: {string.Join(", ", operators)}");
    }

    private static readonly string[] SystemSortable = { "publishedAt", "updatedAt", "createdAt", "firstPublishedAt", "title" };

    /// <summary>Why the engine refuses a system field, or null.</summary>
    private static string? SystemProblem(string name, bool sorting, string? op, IMethodSymbol method)
    {
        if (sorting)
        {
            return SystemSortable.Contains(name) ? null : $"it isn't a system field you can sort on ({string.Join(", ", SystemSortable)}); name a content field with a lambda";
        }
        if (method.Name == "WhereIn")
        {
            // One overload takes ids, the other text.
            var taken = method.Parameters[1].Type is INamedTypeSymbol { TypeArguments: { Length: 1 } item } && item[0].SpecialType == SpecialType.System_String
                ? new[] { "type", "locale" } : new[] { "id", "parent" };
            return taken.Contains(name) ? null : $"WhereIn with these values takes the system field {string.Join(" or ", taken)}; name a content field with a lambda";
        }
        if (SystemOperatorsOf(name) is not { } operators)
        {
            return $"it isn't a system field you can filter on ({string.Join(", ", SystemFilterable)}); name a content field with a lambda";
        }
        return op is null || operators.Contains(op) ? null : $"it doesn't take '{op}'; its operators: {string.Join(", ", operators)}";
    }

    /// <summary>The system fields a filter names; <c>folder</c> is left out, since the engine refuses it until the library has folders.</summary>
    private static readonly string[] SystemFilterable = { "id", "type", "parent", "ancestor", "publishedAt", "updatedAt", "createdAt", "firstPublishedAt", "locale" };

    /// <summary>The operators a system field takes, as <c>QueryParser.OperatorsOf</c> has them; null for one that can't be filtered on.</summary>
    private static string[]? SystemOperatorsOf(string name) => name switch
    {
        "id" or "type" or "locale" => new[] { "eq", "ne", "in", "nin" },
        "parent" => new[] { "eq", "ne", "in", "nin", "exists" },
        "ancestor" => new[] { "eq" },
        "publishedAt" or "updatedAt" or "createdAt" or "firstPublishedAt" => new[] { "eq", "ne", "gt", "gte", "lt", "lte" },
        _ => null,
    };

    /// <summary>The operators a field kind takes, as <c>QueryPlan.OperatorsOf</c> has them.</summary>
    private static string[] OperatorsOf(string kind) => kind switch
    {
        "text" or "slug" => Scalar.Concat(new[] { "startsWith", "match" }).ToArray(),
        "decimal" => new[] { "eq", "ne", "in", "nin", "exists" },
        "number" or "date" or "time" or "instant" or "enum" => Scalar,
        "boolean" => new[] { "eq", "ne", "exists" },
        "ref" or "asset" => new[] { "eq", "ne", "in", "nin", "exists" },
        "refs" or "list" => new[] { "contains", "exists" },
        _ => new string[0],
    };

    private static string KindOf(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }
        if (ModelParser.MapScalar(type) is { } mapped)
        {
            return mapped.Kind;
        }
        if (type.TypeKind == TypeKind.Enum)
        {
            return "enum";
        }
        // A list of scalars or enums; a list of plain objects has no operators.
        return type is INamedTypeSymbol { IsGenericType: true } list && list.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IReadOnlyList<T>" &&
            (ModelParser.MapScalar(list.TypeArguments[0]) is not null || list.TypeArguments[0].TypeKind == TypeKind.Enum) ? "list" : "object";
    }

    /// <summary>A field's property by name, as the model reads fields: a base type's declaration first, so its attributes count.</summary>
    private static IPropertySymbol? FieldProperty(INamedTypeSymbol type, string name) =>
        ModelParser.FieldProperties(type).FirstOrDefault(p => p.Name == name);

    private static string Key(string name) => ModelParser.CamelCase(name);

    private static bool Has(ISymbol symbol, string attribute) => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attribute);

    private static bool HasAllowedIn(INamedTypeSymbol type, ISet<INamedTypeSymbol> modelAllowedTypes) =>
        modelAllowedTypes.Contains(type.OriginalDefinition)
        || type.GetAttributes().Any(a => a.AttributeClass is { IsGenericType: true } c && c.OriginalDefinition.ToDisplayString().StartsWith("Aronia.AllowedInAttribute<", StringComparison.Ordinal));

    /// <summary>The package types the model class limits to sites with <c>[AllowedIn(typeof(T), …)]</c>, in this assembly or a referenced model's.</summary>
    private static HashSet<INamedTypeSymbol> ModelAllowedTypes(Compilation compilation)
    {
        var result = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var type in ModelAssemblies(compilation).SelectMany(a => Types(a.GlobalNamespace)))
        {
            foreach (var attribute in type.GetAttributes().Where(a => a.AttributeClass is { IsGenericType: false } c && c.ToDisplayString() == "Aronia.AllowedInAttribute"))
            {
                if (attribute.ConstructorArguments.FirstOrDefault() is { Kind: TypedConstantKind.Type, Value: INamedTypeSymbol allowed })
                {
                    result.Add(allowed.OriginalDefinition);
                }
            }
        }
        return result;
    }

    private static bool Is(INamedTypeSymbol type, INamedTypeSymbol queried)
    {
        for (var at = type; at is not null; at = at.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(at, queried))
            {
                return true;
            }
        }
        return type.AllInterfaces.Contains(queried, SymbolEqualityComparer.Default);
    }

    /// <summary>The types a query can read: pages, entries, assets and standalone components, here and in referenced models, except package component types the model leaves out.</summary>
    private static IReadOnlyList<INamedTypeSymbol> EntryTypes(Compilation compilation)
    {
        var assemblies = ModelAssemblies(compilation).ToList();
        var excluded = ExcludedTypes(assemblies);
        return assemblies.SelectMany(a => Types(a.GlobalNamespace))
            .Where(t => t is { IsAbstract: false, TypeKind: TypeKind.Class } && t.GetAttributes().Any(IsEntryKind) && !excluded.Contains(t.OriginalDefinition)).ToList();
    }

    private static IEnumerable<IAssemblySymbol> ModelAssemblies(Compilation compilation) =>
        compilation.SourceModule.ReferencedAssemblySymbols
            .Where(a => a.Name == "Aronia.Abstractions" || a.Modules.Any(m => m.ReferencedAssemblies.Any(r => r.Name == "Aronia.Abstractions")))
            .Append(compilation.Assembly);

    /// <summary>The package component types left out by <c>[ContentModel(Except = […])]</c> on a model class, in this or a referenced model assembly.</summary>
    private static HashSet<INamedTypeSymbol> ExcludedTypes(IEnumerable<IAssemblySymbol> assemblies)
    {
        var result = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var type in assemblies.SelectMany(a => Types(a.GlobalNamespace)))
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

    private static bool IsEntryKind(AttributeData attribute) => attribute.AttributeClass?.ToDisplayString() switch
    {
        "Aronia.PageAttribute" or "Aronia.EntryAttribute" or "Aronia.AssetAttribute" => true,
        "Aronia.ComponentAttribute" => attribute.NamedArguments.Any(a => a.Key == "Standalone" && a.Value.Value is true),
        _ => false,
    };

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
}
