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
/// getter (or a partial property's method) names is seen, not what a method it calls reads, and a bool that only says whether the field has a value is fine. <c>[RequiresPermission]</c> is left out: it is mostly about who writes a field, and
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
        if (ComputedBy(context.OwningSymbol) is not { } computed)
        {
            return;
        }
        var missing = Rules.Where(r => !Has(computed, r)).ToList();
        if (missing.Count == 0)
        {
            return;
        }
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var read in context.OperationBlocks.SelectMany(b => b.DescendantsAndSelf()))
        {
            // Calling another computed value's method reads that value, past its rule.
            var (instance, source) = read switch
            {
                IPropertyReferenceOperation property => (property.Instance, property.Property),
                IInvocationOperation call => (call.Instance, ComputedBy(call.TargetMethod)),
                _ => (null, null),
            };
            if (source is null || instance is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } || Named(read)
                || (computed.Type.SpecialType == SpecialType.System_Boolean && OnlyTestedForNull(read)))
            {
                continue;
            }
            foreach (var rule in missing)
            {
                if (Has(source, rule) && reported.Add(rule + " " + source.Name))
                {
                    context.ReportDiagnostic(Diagnostic.Create(RuleNotDeclared, computed.Locations.FirstOrDefault(), computed.Name, source.Name, rule));
                }
            }
        }
    }

    /// <summary>The computed property a getter is of, or a partial one's method computes; null for anything else.</summary>
    private static IPropertySymbol? ComputedBy(ISymbol owner) => owner switch
    {
        IMethodSymbol { MethodKind: MethodKind.PropertyGet, AssociatedSymbol: IPropertySymbol property } when Has(property, "Computed") => property,
        IMethodSymbol { MethodKind: MethodKind.Ordinary, Parameters.Length: 0 } method =>
            method.ContainingType.GetMembers().OfType<IPropertySymbol>().FirstOrDefault(p => ModelParser.ComputeMethod(p.Name) == method.Name && p.IsPartialDefinition && Has(p, "Computed")),
        _ => null,
    };

    /// <summary>Whether a read is only compared with null (<c>Email is not null</c>, <c>Email != null</c>, <c>Age.HasValue</c>), so a bool says no more than whether there is a value.</summary>
    private static bool OnlyTestedForNull(IOperation read)
    {
        var parent = read.Parent;
        while (parent is IConversionOperation { IsImplicit: true } or IParenthesizedOperation)
        {
            read = parent;
            parent = parent.Parent;
        }
        return parent switch
        {
            IIsPatternOperation test => IsNull(test.Pattern),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } test => IsNullConstant(test.LeftOperand == read ? test.RightOperand : test.LeftOperand),
            IPropertyReferenceOperation { Property: { Name: "HasValue", ContainingType.OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } } => true,
            _ => false,
        };

        static bool IsNull(IPatternOperation pattern) => pattern switch
        {
            INegatedPatternOperation not => IsNull(not.Pattern),
            IConstantPatternOperation constant => IsNullConstant(constant.Value),
            _ => false,
        };

        static bool IsNullConstant(IOperation operation) => operation.ConstantValue is { HasValue: true, Value: null };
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
        FieldDeclarations.EffectiveAttributes(property).Any(a => a.AttributeClass is { ContainingNamespace: { Name: "Aronia", ContainingNamespace.IsGlobalNamespace: true } } type && type.Name == attribute + "Attribute");
}
