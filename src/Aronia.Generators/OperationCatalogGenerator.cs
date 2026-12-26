using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Aronia.Generators;

internal sealed record OperationModel(
    string Name,
    string TypeName,
    string? ResultType,
    string EffectExpression,
    string Scope,
    string Summary,
    bool Idempotent,
    string? HttpMethod,
    string? HttpPath,
    int HttpStatus,
    LocationInfo? Location)
{
    /// <summary>What <c>[Operation]</c> leaves out of what decides who may run it and how (<c>Effect</c>, <c>Scope</c>): ARN0105.</summary>
    public EquatableArray<string> Unnamed { get; init; } = default;

    public EquatableArray<string> Permissions { get; init; } = default;

    public bool Destructive { get; init; }

    public bool LongRunning { get; init; }

    public bool NoAgents { get; init; }

    public int? MaxInputBytes { get; init; }

    public string? MaxInputBytesSetting { get; init; }

    /// <summary>Summary and input JSON of each example.</summary>
    public EquatableArray<string> Examples { get; init; } = default;

    /// <summary>Fully qualified enum member expressions of the reasons.</summary>
    public EquatableArray<string> Reasons { get; init; } = default;

    /// <summary>The MCP tool name from <c>[McpTool]</c>, or null.</summary>
    public string? McpToolName { get; init; }

    public string? McpToolDescription { get; init; }

    /// <summary>The MCP tool's title from <c>[McpTool]</c>, or null.</summary>
    public string? McpToolTitle { get; init; }

    /// <summary>Whether <c>[McpTool]</c> sets <c>Assistant = true</c>.</summary>
    public bool McpToolAssistant { get; init; }
}

internal sealed record HandlerModel(string HandlerType, string OperationType, string ResultType, LocationInfo? Location);

internal sealed record CatalogModel(string? Namespace, string ClassName, string? Module, LocationInfo? Location);

/// <summary>
/// Builds the operation catalog: every <c>[Operation]</c> record in the assembly, bound to its handler, with its
/// metadata and HTTP projection. The catalog class is a partial static class marked <c>[OperationCatalog]</c>.
/// No reflection is needed at runtime to discover operations or dispatch them.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class OperationCatalogGenerator : IIncrementalGenerator
{
    private const string OperationAttribute = "Aronia.Operations.OperationAttribute";
    private const string HttpEndpointAttribute = "Aronia.Operations.HttpEndpointAttribute";
    private const string ExampleAttribute = "Aronia.Operations.OperationExampleAttribute";
    private const string ReasonsAttribute = "Aronia.Operations.OperationReasonsAttribute";
    private const string CatalogAttribute = "Aronia.Operations.OperationCatalogAttribute";
    private const string OperationInterface = "Aronia.Operations.IOperation<TResult>";
    /// <summary>The value of <c>Scopes.None</c>, which the catalog writes as an empty scope.</summary>
    private const string NoScope = "none";
    private const string HandlerInterface = "Aronia.Operations.IOperationHandler<TOperation, TResult>";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var operations = context.SyntaxProvider.ForAttributeWithMetadataName(
            OperationAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => ParseOperation((INamedTypeSymbol)ctx.TargetSymbol, ctx.Attributes[0]));

        var handlers = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (ctx, _) => ctx.SemanticModel.GetDeclaredSymbol(ctx.Node) is INamedTypeSymbol symbol ? ParseHandler(symbol) : null)
            .Where(static h => h is not null);

        var catalogs = context.SyntaxProvider.ForAttributeWithMetadataName(
            CatalogAttribute,
            static (node, _) => node is ClassDeclarationSyntax,
            static (ctx, _) =>
            {
                var symbol = (INamedTypeSymbol)ctx.TargetSymbol;
                return new CatalogModel(
                    symbol.ContainingNamespace.IsGlobalNamespace ? null : CSharpNames.Namespace(symbol.ContainingNamespace),
                    symbol.Name,
                    ctx.Attributes[0].NamedArguments.FirstOrDefault(a => a.Key == "Module").Value.Value as string,
                    LocationInfo.From(symbol.Locations.FirstOrDefault()));
            });

        var input = operations.Collect().Combine(handlers.Collect()).Combine(catalogs.Collect());
        context.RegisterSourceOutput(input, static (spc, data) =>
        {
            var ((ops, hs), cats) = data;
            Emit(spc, ops.GroupBy(o => o.TypeName).Select(g => g.First()).ToList(), hs.Select(h => h!).Distinct().ToList(), cats.Distinct().ToList());
        });
    }

    private static OperationModel ParseOperation(INamedTypeSymbol type, AttributeData attribute)
    {
        var name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? "" : "";
        string Named(string key) => attribute.NamedArguments.FirstOrDefault(a => a.Key == key).Value.Value as string ?? "";
        var effect = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Effect").Value;
        var effectExpression = effect.Kind == TypedConstantKind.Enum
            ? $"(global::Aronia.Operations.Effect){effect.Value}"
            : "global::Aronia.Operations.Effect.Read";
        var scope = Named("Scope");
        var unnamed = new List<string>();
        if (effect.Kind != TypedConstantKind.Enum)
        {
            unnamed.Add("Effect");
        }
        if (string.IsNullOrWhiteSpace(scope))
        {
            unnamed.Add("Scope");
        }
        var idempotent = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Idempotent").Value.Value as bool? ?? false;

        var result = type.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == OperationInterface);
        var http = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == HttpEndpointAttribute);
        var mcpTool = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Aronia.Operations.McpToolAttribute");
        var status = http?.NamedArguments.FirstOrDefault(a => a.Key == "SuccessStatus").Value.Value as int? ?? 200;

        var permissions = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Permissions").Value;
        var examples = type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == ExampleAttribute && a.ConstructorArguments.Length == 2)
            .SelectMany(a => new[] { a.ConstructorArguments[0].Value as string ?? "", a.ConstructorArguments[1].Value as string ?? "" });
        var reasons = new List<string>();
        foreach (var reasonsAttribute in type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == ReasonsAttribute && a.ConstructorArguments.Length == 1))
        {
            foreach (var reason in reasonsAttribute.ConstructorArguments[0].Values)
            {
                if (reason.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType &&
                    enumType.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, reason.Value)) is { } member)
                {
                    reasons.Add(CSharpNames.FullName(enumType) + "." + CSharpNames.Identifier(member.Name));
                }
            }
        }

        return new OperationModel(
            name,
            CSharpNames.FullName(type),
            result is null ? null : CSharpNames.FullName(result.TypeArguments[0]),
            effectExpression,
            scope == NoScope ? "" : scope,
            Named("Summary"),
            idempotent,
            http?.ConstructorArguments[0].Value as string,
            http?.ConstructorArguments[1].Value as string,
            status,
            LocationInfo.From(type.Locations.FirstOrDefault()))
        {
            Unnamed = unnamed.ToEquatableArray(),
            Permissions = (permissions is { Kind: TypedConstantKind.Array, IsNull: false } ? permissions.Values.Select(v => v.Value as string ?? "") : Enumerable.Empty<string>()).ToEquatableArray(),
            Destructive = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Destructive").Value.Value as bool? ?? false,
            LongRunning = attribute.NamedArguments.FirstOrDefault(a => a.Key == "LongRunning").Value.Value as bool? ?? false,
            NoAgents = attribute.NamedArguments.FirstOrDefault(a => a.Key == "NoAgents").Value.Value as bool? ?? false,
            MaxInputBytes = attribute.NamedArguments.FirstOrDefault(a => a.Key == "MaxInputBytes").Value.Value as int?,
            MaxInputBytesSetting = attribute.NamedArguments.FirstOrDefault(a => a.Key == "MaxInputBytesSetting").Value.Value as string,
            Examples = examples.ToEquatableArray(),
            Reasons = reasons.ToEquatableArray(),
            McpToolName = mcpTool?.ConstructorArguments.FirstOrDefault().Value as string,
            McpToolDescription = mcpTool?.NamedArguments.FirstOrDefault(a => a.Key == "Description").Value.Value as string,
            McpToolTitle = mcpTool?.NamedArguments.FirstOrDefault(a => a.Key == "Title").Value.Value as string,
            McpToolAssistant = mcpTool?.NamedArguments.FirstOrDefault(a => a.Key == "Assistant").Value.Value as bool? ?? false,
        };
    }

    private static HandlerModel? ParseHandler(INamedTypeSymbol type)
    {
        if (type.IsAbstract)
        {
            return null;
        }
        var handler = type.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == HandlerInterface);
        return handler is null
            ? null
            : new HandlerModel(
                CSharpNames.FullName(type),
                CSharpNames.FullName(handler.TypeArguments[0]),
                CSharpNames.FullName(handler.TypeArguments[1]),
                LocationInfo.From(type.Locations.FirstOrDefault()));
    }

    private static void Emit(SourceProductionContext context, List<OperationModel> operations, List<HandlerModel> handlers, List<CatalogModel> catalogs)
    {
        if (catalogs.Count == 0)
        {
            return;
        }

        var bound = new List<(OperationModel Operation, HandlerModel Handler)>();
        foreach (var group in operations.GroupBy(o => o.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            foreach (var op in group)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.DuplicateOperation, op.Location?.ToLocation(), group.Key));
            }
        }

        foreach (var operation in operations.OrderBy(o => o.Name, StringComparer.Ordinal))
        {
            if (operation.Unnamed.Count > 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.UndeclaredAccess, operation.Location?.ToLocation(), operation.Name,
                    string.Join(" and its ", operation.Unnamed.Select(n => n.ToLowerInvariant())), string.Join(" and ", operation.Unnamed)));
            }
            if (operation.ResultType is null)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.NotAnOperation, operation.Location?.ToLocation(), operation.TypeName));
                continue;
            }
            var matching = handlers.Where(h => h.OperationType == operation.TypeName).ToList();
            if (matching.Count == 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.MissingHandler, operation.Location?.ToLocation(), operation.Name, operation.TypeName));
                continue;
            }
            if (matching.Count > 1)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.DuplicateHandler, matching[1].Location?.ToLocation(), operation.TypeName));
                continue;
            }
            bound.Add((operation, matching[0]));
        }

        var files = CSharpNames.FileNames(catalogs.Select(c => (c.Namespace + "." + c.ClassName, c.ClassName)));
        foreach (var catalog in catalogs)
        {
            var sb = new StringBuilder();
            sb.Append("// <auto-generated/>\n#nullable enable\n\n");
            if (catalog.Namespace is not null)
            {
                sb.Append("namespace ").Append(catalog.Namespace).Append(";\n\n");
            }
            sb.Append("partial class ").Append(CSharpNames.Identifier(catalog.ClassName)).Append('\n');
            sb.Append("{\n");
            sb.Append("    /// <summary>Every operation declared in this assembly, bound to its handler.</summary>\n");
            sb.Append("    public static global::System.Collections.Generic.IReadOnlyList<global::Aronia.Operations.OperationDescriptor> Descriptors { get; } =\n");
            sb.Append("    [\n");
            foreach (var (op, handler) in bound)
            {
                sb.Append("        global::Aronia.Operations.OperationDescriptor.Create<").Append(op.TypeName).Append(", ").Append(op.ResultType).Append(", ").Append(handler.HandlerType).Append(">(\n");
                sb.Append("            new global::Aronia.Operations.OperationMetadata(").Append(Literal(op.Name)).Append(", ").Append(op.EffectExpression).Append(", ")
                    .Append(Literal(op.Scope)).Append(", ").Append(Literal(op.Summary)).Append(", ").Append(op.Idempotent ? "true" : "false").Append(")\n");
                sb.Append("            {\n");
                sb.Append("                Permissions = [").Append(string.Join(", ", op.Permissions.Select(Literal))).Append("],\n");
                sb.Append("                Destructive = ").Append(op.Destructive ? "true" : "false").Append(",\n");
                sb.Append("                LongRunning = ").Append(op.LongRunning ? "true" : "false").Append(",\n");
                sb.Append("                NoAgents = ").Append(op.NoAgents ? "true" : "false").Append(",\n");
                if (op.MaxInputBytes is { } maxInputBytes)
                {
                    sb.Append("                MaxInputBytes = ").Append(maxInputBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(",\n");
                }
                if (op.MaxInputBytesSetting is not null)
                {
                    sb.Append("                MaxInputBytesSetting = ").Append(Literal(op.MaxInputBytesSetting)).Append(",\n");
                }
                sb.Append("                Examples = [");
                for (var i = 0; i + 1 < op.Examples.Count; i += 2)
                {
                    sb.Append(i == 0 ? "" : ", ").Append("new global::Aronia.Operations.OperationExample(").Append(Literal(op.Examples[i])).Append(", ").Append(Literal(op.Examples[i + 1])).Append(')');
                }
                sb.Append("],\n");
                sb.Append("                Reasons = [").Append(string.Join(", ", op.Reasons.Select(r => $"global::Aronia.Problems.ReasonRef.From({r})"))).Append("],\n");
                if (catalog.Module is not null)
                {
                    sb.Append("                Module = ").Append(Literal(catalog.Module)).Append(",\n");
                }
                if (op.McpToolName is not null)
                {
                    sb.Append("                McpTool = new global::Aronia.Operations.McpToolMetadata(").Append(Literal(op.McpToolName)).Append(", ")
                        .Append(op.McpToolDescription is null ? "null" : Literal(op.McpToolDescription)).Append(", ")
                        .Append(op.McpToolTitle is null ? "null" : Literal(op.McpToolTitle)).Append(')')
                        .Append(op.McpToolAssistant ? " { Assistant = true }" : "").Append(",\n");
                }
                sb.Append("            },\n");
                sb.Append("            ");
                if (op.HttpMethod is not null && op.HttpPath is not null)
                {
                    sb.Append("new global::Aronia.Operations.HttpEndpointMetadata(").Append(Literal(op.HttpMethod)).Append(", ").Append(Literal(op.HttpPath)).Append(", ")
                        .Append(op.HttpStatus.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(")");
                }
                else
                {
                    sb.Append("null");
                }
                sb.Append("),\n");
            }
            sb.Append("    ];\n\n");
            sb.Append("    /// <summary>Registers every handler in this assembly with dependency injection.</summary>\n");
            sb.Append("    public static void AddHandlers(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)\n");
            sb.Append("    {\n");
            foreach (var (_, handler) in bound)
            {
                sb.Append("        global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddTransient<")
                    .Append(handler.HandlerType).Append(">(services);\n");
            }
            sb.Append("    }\n");
            sb.Append("}\n");
            context.AddSource($"{files[catalog.Namespace + "." + catalog.ClassName]}.Catalog.g.cs", sb.ToString());
        }
    }

    private static string Literal(string value)
    {
        var sb = new StringBuilder();
        JString.WriteString(sb, value);
        return sb.ToString();
    }
}
