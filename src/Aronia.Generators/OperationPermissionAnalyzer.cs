using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Aronia.Generators;

/// <summary>
/// Finds an <c>[Operation]</c> that does more than read and asks its caller for no permission, so everyone who can sign in may run
/// it (docs/spec/10-platform.md#modules). An analyzer rather than a diagnostic of <see cref="OperationCatalogGenerator"/>, whose
/// diagnostics ignore <c>#pragma</c>: an author who means it says so there.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OperationPermissionAnalyzer : DiagnosticAnalyzer
{
    public static readonly DiagnosticDescriptor NoPermission = new(
        "ARN0106", "An operation that writes asks for no permission",
        "The operation '{0}' writes but asks its caller for no permission, and its scope '{1}' implies none: everyone who can sign in may run it, whatever their role. Add Permissions to [Operation] (or implement IRequiresPermissions), or silence this warning if it is meant for everyone.",
        "Aronia.Catalog", DiagnosticSeverity.Warning, true);

    /// <summary>The scopes the policy asks the permission of the same name for: <c>AccessRules.PermissionOf</c>, which a test compares.</summary>
    private static readonly HashSet<string> ScopesWithPermission = new(StringComparer.Ordinal)
    {
        "content:read", "content:write", "content:publish", "content:delete", "schema:apply", "forms:read",
    };

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(NoPermission);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(Check, SymbolKind.NamedType);
    }

    private static void Check(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.GetAttributes().FirstOrDefault(a => IsOperations(a.AttributeClass, "OperationAttribute")) is not { } operation)
        {
            return;
        }
        TypedConstant Named(string key) => operation.NamedArguments.FirstOrDefault(a => a.Key == key).Value;
        // One that doesn't name its effect or its scope is ARN0105's. Effect.Read is 0.
        if (Named("Effect") is not { Kind: TypedConstantKind.Enum, Value: not 0 }
            || Named("Scope").Value is not string scope || string.IsNullOrWhiteSpace(scope) || ScopesWithPermission.Contains(scope)
            || Named("Permissions") is { Kind: TypedConstantKind.Array, IsNull: false, Values.Length: > 0 }
            || type.AllInterfaces.Any(i => IsOperations(i, "IRequiresPermissions")))
        {
            return;
        }
        context.ReportDiagnostic(Diagnostic.Create(
            NoPermission,
            operation.ApplicationSyntaxReference is { } syntax ? Location.Create(syntax.SyntaxTree, syntax.Span) : type.Locations.FirstOrDefault(),
            operation.ConstructorArguments.FirstOrDefault().Value as string ?? type.Name, scope));
    }

    private static bool IsOperations(INamedTypeSymbol? type, string name) =>
        type is { ContainingNamespace: { Name: "Operations", ContainingNamespace: { Name: "Aronia", ContainingNamespace.IsGlobalNamespace: true } } } && type.Name == name;
}
