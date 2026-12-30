using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using ResolvedValue = Aronia.Generators.FieldDefaults.ResolvedValue;

namespace Aronia.Generators;

/// <summary>
/// ARN0052: reads a site type's constructors through Roslyn operations, never syntax matching. It starts from the
/// parameterless constructor that makes a new instance (explicit, primary, or the implicit one) and follows base and
/// this constructor calls with the argument values passed, including positional primary-constructor parameters.
/// Only diagnostics are returned; no symbol or operation enters the model.
/// </summary>
internal static class ConstructorAssignmentChecker
{
    private sealed record Source(IConstructorBodyOperation? Operation, SyntaxNode Syntax, SemanticModel Model, bool Primary, IInvocationOperation? PrimaryBaseInvocation = null);

    public static bool HasConstructors(INamedTypeSymbol type, Compilation compilation)
    {
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            var definition = current.OriginalDefinition;
            if (!definition.DeclaringSyntaxReferences.Any(r => compilation.SyntaxTrees.Contains(r.SyntaxTree)))
            {
                continue;
            }
            foreach (var reference in definition.DeclaringSyntaxReferences)
            {
                var syntax = reference.GetSyntax();
                if (!compilation.SyntaxTrees.Contains(syntax.SyntaxTree))
                {
                    continue;
                }
                if (syntax is TypeDeclarationSyntax declaration &&
                    (declaration.ParameterList is not null || declaration.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Any() == true))
                {
                    return true;
                }
                if (syntax is TypeDeclarationSyntax typeSyntax && typeSyntax.Members.OfType<ConstructorDeclarationSyntax>().Any())
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static void Check(INamedTypeSymbol type, Compilation compilation, List<FieldModel> fields, List<DiagnosticInfo> diagnostics)
    {
        var fieldMap = new Dictionary<string, FieldModel>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!field.BuiltIn)
            {
                fieldMap[field.PropertyName] = field;
            }
        }
        if (fieldMap.Count == 0)
        {
            return;
        }
        var storedFields = FieldDeclarations.Fields(type).ToDictionary(p => p.Name, StringComparer.Ordinal);
        if (storedFields.Count == 0)
        {
            return;
        }
        var checker = new Run(type, compilation, fieldMap, storedFields, diagnostics);
        checker.Start();
    }

    private sealed class Run(INamedTypeSymbol target, Compilation compilation,
        IReadOnlyDictionary<string, FieldModel> fieldMap, IReadOnlyDictionary<string, IPropertySymbol> storedFields,
        List<DiagnosticInfo> diagnostics)
    {
        private readonly Dictionary<IMethodSymbol, Source?> _sources = new(SymbolEqualityComparer.Default);

        public void Start()
        {
            var definition = target.OriginalDefinition;
            var constructor = definition.InstanceConstructors
                .Where(c => !c.IsStatic && !IsCopyConstructor(c) && c.Parameters.Length == 0)
                .OrderBy(c => c.IsImplicitlyDeclared ? 1 : 0)
                .FirstOrDefault();
            if (constructor is null)
            {
                return;
            }
            if (constructor.IsImplicitlyDeclared && FindSource(constructor) is null)
            {
                var syntax = ModelParser.SyntaxIn<TypeDeclarationSyntax>(compilation, definition.DeclaringSyntaxReferences);
                if (syntax is not null)
                {
                    ProcessImplicitConstructor(syntax);
                }
                return;
            }
            ProcessConstructor(constructor, new Dictionary<string, ResolvedValue>(StringComparer.Ordinal), 0);
        }

        private void ProcessImplicitConstructor(TypeDeclarationSyntax syntax)
        {
            var baseConstructor = ImplicitlyCallableBaseConstructor(target.BaseType, target.OriginalDefinition);
            if (baseConstructor is not null)
            {
                ProcessCall(baseConstructor, null, new Dictionary<string, ResolvedValue>(StringComparer.Ordinal), syntax, 0);
            }
        }

        /// <summary>
        /// The constructor C# calls for an implicit <c>base()</c>: accessible from <paramref name="derivedType"/>,
        /// preferring one without parameters, then all-optional, then params. More than one at that level is not
        /// guessed.
        /// </summary>
        private IMethodSymbol? ImplicitlyCallableBaseConstructor(INamedTypeSymbol? baseType, INamedTypeSymbol derivedType)
        {
            if (baseType is null)
            {
                return null;
            }
            var candidates = baseType.InstanceConstructors
                .Where(c => !c.IsStatic && !IsCopyConstructor(c) && compilation.IsSymbolAccessibleWithin(c, derivedType))
                .ToList();
            var matching = candidates.Where(c => c.Parameters.Length == 0).ToList();
            if (matching.Count > 0)
            {
                return matching.Count == 1 ? matching[0] : null;
            }
            matching = candidates.Where(c => c.Parameters.Length > 0 && c.Parameters.All(p => p.IsOptional && !p.IsParams)).ToList();
            if (matching.Count > 0)
            {
                return matching.Count == 1 ? matching[0] : null;
            }
            matching = candidates.Where(c => c.Parameters.Any(p => p.IsParams) && c.Parameters.All(p => p.IsOptional || p.IsParams)).ToList();
            return matching.Count == 1 ? matching[0] : null;
        }

        private static bool IsCopyConstructor(IMethodSymbol constructor) =>
            constructor.Parameters.Length == 1 &&
            constructor.ContainingType?.OriginalDefinition is { } containing &&
            SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type.OriginalDefinition, containing);

        private Source? FindSource(IMethodSymbol constructor)
        {
            var definition = constructor.OriginalDefinition;
            if (_sources.TryGetValue(definition, out var found))
            {
                return found;
            }
            foreach (var reference in definition.DeclaringSyntaxReferences)
            {
                var syntax = reference.GetSyntax();
                if (!compilation.SyntaxTrees.Contains(syntax.SyntaxTree) || syntax is not ConstructorDeclarationSyntax constructorSyntax)
                {
                    continue;
                }
                var model = compilation.GetSemanticModel(syntax.SyntaxTree);
                if (model.GetDeclaredSymbol(constructorSyntax) is IMethodSymbol declared &&
                    SameSymbol(declared, definition) && model.GetOperation(constructorSyntax) is IConstructorBodyOperation operation)
                {
                    var source = new Source(operation, constructorSyntax, model, false);
                    _sources[definition] = source;
                    return source;
                }
            }
            var containing = definition.ContainingType?.OriginalDefinition;
            if (containing is not null)
            {
                foreach (var reference in containing.DeclaringSyntaxReferences)
                {
                    var syntax = reference.GetSyntax();
                    if (!compilation.SyntaxTrees.Contains(syntax.SyntaxTree) || syntax is not TypeDeclarationSyntax declaration ||
                        declaration.ParameterList is not { } parameters)
                    {
                        continue;
                    }
                    var names = parameters.Parameters.Select(p => p.Identifier.ValueText).ToList();
                    if (!definition.Parameters.Select(p => p.Name).SequenceEqual(names, StringComparer.Ordinal))
                    {
                        continue;
                    }
                    var model = compilation.GetSemanticModel(syntax.SyntaxTree);
                    IInvocationOperation? primaryBase = null;
                    if (declaration.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault() is { } primaryBaseSyntax)
                    {
                        primaryBase = model.GetOperation(primaryBaseSyntax) as IInvocationOperation
                            ?? model.GetOperation(primaryBaseSyntax)?.DescendantsAndSelf().OfType<IInvocationOperation>().FirstOrDefault(i => i.TargetMethod.MethodKind == MethodKind.Constructor);
                    }
                    var source = new Source(model.GetOperation(syntax) as IConstructorBodyOperation, syntax, model, true, primaryBase);
                    _sources[definition] = source;
                    return source;
                }
            }
            _sources[definition] = null;
            return null;
        }

        private void ProcessConstructor(IMethodSymbol constructor, IReadOnlyDictionary<string, ResolvedValue> parameters, int depth)
        {
            if (depth > 16 || IsCopyConstructor(constructor))
            {
                return;
            }
            if (FindSource(constructor) is not { } source)
            {
                // A constructor the compiler made has no source of its own: follow the base constructor it calls.
                if (constructor.IsImplicitlyDeclared &&
                    ModelParser.SyntaxIn<TypeDeclarationSyntax>(compilation, constructor.ContainingType.OriginalDefinition.DeclaringSyntaxReferences) is { } declaration)
                {
                    ProcessImplicitBaseCall(constructor, declaration, parameters, depth);
                }
                return;
            }
            IInvocationOperation? invocation = source.PrimaryBaseInvocation
                ?? (source.Operation?.Initializer is { } initializer ? FindConstructorInvocation(initializer) : null);
            if (invocation is not null)
            {
                ProcessCall(invocation.TargetMethod, invocation, parameters, source.Syntax, depth);
            }
            else if (source.Syntax is ConstructorDeclarationSyntax { Initializer: null } explicitSyntax)
            {
                ProcessImplicitBaseCall(constructor, explicitSyntax, parameters, depth);
            }
            else if (source.Primary && source.Syntax is TypeDeclarationSyntax declaration &&
                declaration.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Any() != true)
            {
                ProcessImplicitBaseCall(constructor, declaration, parameters, depth);
            }
            var constructorType = constructor.ContainingType?.Name ?? target.Name;
            if (source.Operation?.BlockBody is { } block)
            {
                VisitAssignments(block, parameters, constructorType);
            }
            else if (source.Operation?.ExpressionBody is { } expression)
            {
                VisitAssignments(expression, parameters, constructorType);
            }
        }

        private void ProcessImplicitBaseCall(IMethodSymbol constructor, SyntaxNode sourceSyntax, IReadOnlyDictionary<string, ResolvedValue> parameters, int depth)
        {
            var baseConstructor = ImplicitlyCallableBaseConstructor(constructor.ContainingType?.BaseType, constructor.ContainingType?.OriginalDefinition ?? target.OriginalDefinition);
            if (baseConstructor is not null)
            {
                ProcessCall(baseConstructor, null, parameters, sourceSyntax, depth);
            }
        }

        private static IInvocationOperation? FindConstructorInvocation(IOperation operation)
        {
            if (operation is IInvocationOperation invocation && invocation.TargetMethod.MethodKind == MethodKind.Constructor)
            {
                return invocation;
            }
            foreach (var child in operation.ChildOperations)
            {
                if (child is IAnonymousFunctionOperation or ILocalFunctionOperation)
                {
                    continue;
                }
                if (FindConstructorInvocation(child) is { } nested)
                {
                    return nested;
                }
            }
            return null;
        }

        private void ProcessCall(IMethodSymbol targetConstructor, IInvocationOperation? invocation,
            IReadOnlyDictionary<string, ResolvedValue> callerParameters, SyntaxNode callSyntax, int depth)
        {
            if (IsCopyConstructor(targetConstructor))
            {
                return;
            }
            var invocationArguments = invocation?.Arguments;
            var source = FindSource(targetConstructor);
            var primary = source?.Primary == true;

            var passed = new Dictionary<string, ResolvedValue>(StringComparer.Ordinal);
            foreach (var parameter in targetConstructor.Parameters)
            {
                IArgumentOperation? argument = invocationArguments?.FirstOrDefault(a => a.Parameter is { } argumentParameter && SameSymbol(argumentParameter, parameter));
                ResolvedValue value;
                if (argument is not null)
                {
                    value = argument.ArgumentKind == ArgumentKind.DefaultValue
                        ? DefaultArgumentValue(parameter, argument, callerParameters)
                        : Resolve(argument.Value, callerParameters, 0);
                }
                else if (parameter.HasExplicitDefaultValue)
                {
                    value = new ResolvedValue(true, parameter.ExplicitDefaultValue, false);
                }
                else
                {
                    value = ResolvedValue.Unknown;
                }
                passed[parameter.Name!] = value;
                if (primary && IsStoredProperty(targetConstructor.ContainingType, parameter.Name!, out var property, out var field)
                    && TakesParameter(property, parameter.Name!))
                {
                    if (!FieldDefaults.Matches(field, property, value, argument?.Value, compilation))
                    {
                        Report(targetConstructor.ContainingType?.Name ?? target.Name, property, field,
                            argument?.Syntax.GetLocation() ?? callSyntax.GetLocation());
                    }
                }
            }
            if (depth < 16)
            {
                ProcessConstructor(targetConstructor, passed, depth + 1);
            }
        }

        /// <summary>
        /// Whether a primary constructor's parameter is the property's value: a positional record's own property, or one
        /// written out that is initialised with the parameter. Another property of that name keeps its own initializer.
        /// </summary>
        private static bool TakesParameter(IPropertySymbol property, string parameter) =>
            property.DeclaringSyntaxReferences.Any(r => r.GetSyntax() switch
            {
                ParameterSyntax => true,
                PropertyDeclarationSyntax { Initializer.Value: IdentifierNameSyntax value } => value.Identifier.ValueText == parameter,
                _ => false,
            });

        private ResolvedValue DefaultArgumentValue(IParameterSymbol parameter, IArgumentOperation argument, IReadOnlyDictionary<string, ResolvedValue> callerParameters)
        {
            var resolved = Resolve(argument.Value, callerParameters, 0);
            if (resolved.Known)
            {
                return resolved;
            }
            return parameter.HasExplicitDefaultValue
                ? new ResolvedValue(true, parameter.ExplicitDefaultValue, false)
                : ResolvedValue.Unknown;
        }

        private bool IsStoredProperty(INamedTypeSymbol? type, string name, out IPropertySymbol property, out FieldModel field)
        {
            property = null!;
            field = null!;
            if (type is null || !fieldMap.TryGetValue(name, out var foundField))
            {
                return false;
            }
            var found = type.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault();
            if (found is null || !IsStoredFieldSymbol(storedFields, found))
            {
                return false;
            }
            property = found;
            field = foundField;
            return true;
        }

        private void VisitAssignments(IOperation operation, IReadOnlyDictionary<string, ResolvedValue> parameters, string constructorType)
        {
            // Assignments inside lambdas, local functions and methods the constructor calls are not constructor assignments.
            if (operation is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return;
            }
            switch (operation)
            {
                case IDeconstructionAssignmentOperation deconstruction:
                    CheckDeconstruction(deconstruction.Target, deconstruction.Value, parameters, constructorType);
                    break;
                case ISimpleAssignmentOperation simple:
                    CheckSimpleAssignment(simple.Target, simple.Value, parameters, constructorType);
                    break;
                case ICompoundAssignmentOperation compound when StoredTarget(compound.Target) is { } compoundTarget:
                    if (!compoundTarget.Field.Required &&
                        !(compoundTarget.Stores && FieldDefaults.CompoundKeeps(compound, compoundTarget.Field, Resolve(compound.Value, parameters, 0))))
                    {
                        Report(constructorType, compoundTarget, compound.Target);
                    }
                    break;
                case ICoalesceAssignmentOperation coalescing when StoredTarget(coalescing.Target) is { } coalescingTarget:
                    // It assigns only a field that holds null.
                    if (!coalescingTarget.Field.Required &&
                        !((coalescingTarget.Stores || coalescingTarget.Field.Default.Kind != "null") &&
                            FieldDefaults.CoalescingKeeps(coalescingTarget.Field, Resolve(coalescing.Value, parameters, 0))))
                    {
                        Report(constructorType, coalescingTarget, coalescing.Target);
                    }
                    break;
                case IIncrementOrDecrementOperation increment when StoredTarget(increment.Target) is { } incrementTarget:
                    if (!incrementTarget.Field.Required)
                    {
                        Report(constructorType, incrementTarget, increment.Target);
                    }
                    break;
            }
            foreach (var child in operation.ChildOperations)
            {
                VisitAssignments(child, parameters, constructorType);
            }
        }

        private void CheckSimpleAssignment(IOperation target, IOperation value, IReadOnlyDictionary<string, ResolvedValue> parameters, string constructorType)
        {
            if (StoredTarget(target) is { } assignment && !Keeps(assignment, value, parameters))
            {
                Report(constructorType, assignment, target);
            }
        }

        /// <summary>Whether a field still holds its manifest default after a constructor assigned it <paramref name="value"/>.</summary>
        private bool Keeps(Assignment assignment, IOperation value, IReadOnlyDictionary<string, ResolvedValue> parameters) =>
            assignment.Field.Required ||
            assignment.Stores && FieldDefaults.Matches(assignment.Field, assignment.Property, Resolve(value, parameters, 0), value, compilation);

        private void CheckDeconstruction(IOperation target, IOperation value, IReadOnlyDictionary<string, ResolvedValue> parameters, string constructorType)
        {
            var left = Unwrap(target);
            var right = Unwrap(value);
            if (left is ITupleOperation { Elements.Length: > 0 } leftTuple && right is ITupleOperation { Elements.Length: var count } rightTuple &&
                leftTuple.Elements.Length == count)
            {
                for (var i = 0; i < count; i++)
                {
                    if (leftTuple.Elements[i] is ITupleOperation)
                    {
                        CheckDeconstruction(leftTuple.Elements[i], rightTuple.Elements[i], parameters, constructorType);
                    }
                    else if (StoredTarget(leftTuple.Elements[i]) is { } assignment && !Keeps(assignment, rightTuple.Elements[i], parameters))
                    {
                        Report(constructorType, assignment, leftTuple.Elements[i]);
                    }
                }
                return;
            }
            if (StoredTarget(target) is { } fallback && !fallback.Field.Required)
            {
                Report(constructorType, fallback, target);
            }
        }

        /// <summary>A stored field a constructor assigns, and whether the accessor that call reaches stores the value as it is.</summary>
        private readonly record struct Assignment(IPropertySymbol Property, FieldModel Field, bool Stores);

        private Assignment? StoredTarget(IOperation target)
        {
            var operation = Unwrap(target);
            if (operation is IPropertyReferenceOperation
                {
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance },
                    Property: { } property,
                } &&
                fieldMap.TryGetValue(property.Name, out var field) &&
                IsStoredFieldSymbol(storedFields, property))
            {
                // X = … calls the accessor of the most derived override, base.X = … the one it names.
                var called = operation.Syntax is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } ? property : storedFields[property.Name];
                return new Assignment(property, field, FieldDeclarations.StoresAssignedValue(called, compilation));
            }
            return null;
        }

        private static IOperation Unwrap(IOperation operation)
        {
            while (operation is IConversionOperation { IsImplicit: true } conversion)
            {
                operation = conversion.Operand;
            }
            return operation;
        }

        private ResolvedValue Resolve(IOperation operation, IReadOnlyDictionary<string, ResolvedValue> parameters, int depth)
        {
            if (depth > 16)
            {
                return ResolvedValue.Unknown;
            }
            operation = Unwrap(operation);
            if (operation is IParameterReferenceOperation parameter && parameters.TryGetValue(parameter.Parameter.Name!, out var passed))
            {
                return passed;
            }
            if (IsStringEmpty(operation))
            {
                return new ResolvedValue(true, "", true);
            }
            var constant = operation.ConstantValue;
            if (constant.HasValue)
            {
                return new ResolvedValue(true, constant.Value, false);
            }
            if (operation is IDefaultValueOperation)
            {
                return new ResolvedValue(true, FieldDefaults.DefaultOf(operation.Type), false);
            }
            if (operation is IUnaryOperation unary && Resolve(unary.Operand, parameters, depth + 1) is { Known: true } operand)
            {
                return ApplyUnary(unary, operand);
            }
            return new ResolvedValue(false, null, false, operation);
        }

        private static ResolvedValue ApplyUnary(IUnaryOperation operation, ResolvedValue operand)
        {
            if (operand.Value is bool flag)
            {
                return operation.OperatorKind switch
                {
                    UnaryOperatorKind.Not => new ResolvedValue(true, !flag, false),
                    _ => ResolvedValue.Unknown,
                };
            }
            return ResolvedValue.Unknown;
        }

        private static bool IsStringEmpty(IOperation operation) =>
            operation is IFieldReferenceOperation { Field: { Name: "Empty", ContainingType.SpecialType: SpecialType.System_String } };

        private static bool SameSymbol(ISymbol left, ISymbol right) =>
            SymbolEqualityComparer.Default.Equals(left.OriginalDefinition, right.OriginalDefinition);

        private static bool IsStoredFieldSymbol(IReadOnlyDictionary<string, IPropertySymbol> storedFields, IPropertySymbol property) =>
            storedFields.TryGetValue(property.Name, out var stored) && FieldDeclarations.IsOnOverrideChain(property, stored);

        private void Report(string constructorType, Assignment assignment, IOperation target) =>
            Report(constructorType, assignment.Property, assignment.Field, target.Syntax.GetLocation(), assignment.Stores);

        private void Report(string constructorType, IPropertySymbol property, FieldModel field, Location? location, bool stores = true) =>
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstructorAssignment, location, constructorType,
                property.ContainingType?.Name ?? "", field.PropertyName, stores
                    ? "which the manifest doesn't record: give the field an initializer matching what a new instance holds"
                    : "through an accessor that may store another value than the manifest records: give the field its default in the initializer and remove this assignment"));
    }
}
