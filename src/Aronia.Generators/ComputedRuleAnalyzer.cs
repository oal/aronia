using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Aronia.Generators;

/// <summary>
/// Finds a <c>[Computed]</c> property whose getter reads a field with <c>[Visibility]</c> or <c>[PersonalData]</c> of its own type and that
/// doesn't declare that rule itself (docs/spec/04-schema.md#computed-values-rules): the value is stored, and goes to every reader. Only what the
/// getter names is seen, not what a method it calls reads. <c>[RequiresPermission]</c> is left out: it is mostly about who writes a field, and
/// nobody writes a computed value.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ComputedRuleAnalyzer : DiagnosticAnalyzer
{
    public static readonly DiagnosticDescriptor RuleNotDeclared = new(
        "ARN0041", "A computed value has no rule where a field it reads has one",
        "'{0}' is computed from '{1}', which has [{2}], but has no [{2}] itself: its value goes where the field's doesn't. Give it the attribute, or silence this warning if what it shows is meant for everyone.",
        "Aronia.Model", DiagnosticSeverity.Warning, true);

    private static readonly string[] Rules = { "Visibility", "PersonalData" };

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(RuleNotDeclared);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationBlockAction(Check);
    }

    private static void Check(OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is not IMethodSymbol { MethodKind: MethodKind.PropertyGet, AssociatedSymbol: IPropertySymbol computed } || !Has(computed, "Computed"))
        {
            return;
        }
        var missing = Rules.Where(r => !Has(computed, r)).ToList();
        if (missing.Count == 0)
        {
            return;
        }
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var read in context.OperationBlocks.SelectMany(b => b.DescendantsAndSelf()).OfType<IPropertyReferenceOperation>())
        {
            if (read.Instance is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } || Named(read))
            {
                continue;
            }
            foreach (var rule in missing)
            {
                if (Has(read.Property, rule) && reported.Add(rule + " " + read.Property.Name))
                {
                    context.ReportDiagnostic(Diagnostic.Create(RuleNotDeclared, computed.Locations.FirstOrDefault(), computed.Name, read.Property.Name, rule));
                }
            }
        }
    }

    /// <summary>In <c>nameof</c>, which reads nothing.</summary>
    private static bool Named(IOperation operation)
    {
        for (var parent = operation.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is INameOfOperation)
            {
                return true;
            }
        }
        return false;
    }

    private static bool Has(IPropertySymbol property, string attribute) =>
        property.GetAttributes().Any(a => a.AttributeClass is { ContainingNamespace: { Name: "Aronia", ContainingNamespace.IsGlobalNamespace: true } } type && type.Name == attribute + "Attribute");
}
