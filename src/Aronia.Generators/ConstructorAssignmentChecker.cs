using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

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

    private sealed record ResolvedValue(bool Known, object? Value, bool StringEmpty, IOperation? Origin = null)
    {
        public static readonly ResolvedValue Unknown = new(false, null, false);
    }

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
                if (syntax is RecordDeclarationSyntax record &&
                    (record.ParameterList is not null || record.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Any() == true))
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
        var storedFields = ModelParser.FieldProperties(type).ToDictionary(p => p.Name, StringComparer.Ordinal);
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
            var baseConstructor = ImplicitlyCallableBaseConstructor(target.BaseType);
            if (baseConstructor is not null)
            {
                ProcessCall(baseConstructor, null, new Dictionary<string, ResolvedValue>(StringComparer.Ordinal), syntax, 0);
            }
        }

        /// <summary>The constructor C# calls for an implicit <c>base()</c>: a parameterless one, or one whose parameters are all optional.</summary>
        private static IMethodSymbol? ImplicitlyCallableBaseConstructor(INamedTypeSymbol? baseType)
        {
            if (baseType is null)
            {
                return null;
            }
            var candidates = baseType.InstanceConstructors.Where(c => !c.IsStatic && !IsCopyConstructor(c)).ToList();
            return candidates.FirstOrDefault(c => c.Parameters.Length == 0)
                ?? candidates.FirstOrDefault(c => c.Parameters.Length > 0 && c.Parameters.All(p => p.HasExplicitDefaultValue));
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
                    if (!compilation.SyntaxTrees.Contains(syntax.SyntaxTree) || syntax is not RecordDeclarationSyntax record ||
                        record.ParameterList is not { } parameters)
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
                    if (record.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault() is { } primaryBaseSyntax)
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
            else if (source.Primary && source.Syntax is RecordDeclarationSyntax record &&
                record.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Any() != true)
            {
                ProcessImplicitBaseCall(constructor, record, parameters, depth);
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
            var baseConstructor = ImplicitlyCallableBaseConstructor(constructor.ContainingType?.BaseType);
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
                if (primary && IsStoredProperty(targetConstructor.ContainingType, parameter.Name!, out var property, out var field))
                {
                    if (!MatchesManifestDefault(field, property, value, argument?.Value))
                    {
                        Report(targetConstructor.ContainingType?.Name ?? target.Name, property, field,
                            argument?.Syntax.GetLocation() ?? callSyntax.GetLocation(), diagnostics);
                    }
                }
            }
            if (depth < 16)
            {
                ProcessConstructor(targetConstructor, passed, depth + 1);
            }
        }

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
                        !CompoundKeepsDefault(compound, compoundTarget.Field, Resolve(compound.Value, parameters, 0)))
                    {
                        Report(constructorType, compoundTarget.Property, compoundTarget.Field, compound.Target.Syntax.GetLocation(), diagnostics);
                    }
                    break;
                case ICoalesceAssignmentOperation coalescing when StoredTarget(coalescing.Target) is { } coalescingTarget:
                    if (!coalescingTarget.Field.Required &&
                        !CoalescingKeepsDefault(coalescingTarget.Field, Resolve(coalescing.Value, parameters, 0)))
                    {
                        Report(constructorType, coalescingTarget.Property, coalescingTarget.Field, coalescing.Target.Syntax.GetLocation(), diagnostics);
                    }
                    break;
                case IIncrementOrDecrementOperation increment when StoredTarget(increment.Target) is { } incrementTarget:
                    if (!incrementTarget.Field.Required)
                    {
                        Report(constructorType, incrementTarget.Property, incrementTarget.Field, increment.Target.Syntax.GetLocation(), diagnostics);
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
            if (StoredTarget(target) is not { } assignment)
            {
                return;
            }
            var resolved = Resolve(value, parameters, 0);
            if (!MatchesManifestDefault(assignment.Field, assignment.Property, resolved, value))
            {
                Report(constructorType, assignment.Property, assignment.Field, target.Syntax.GetLocation(), diagnostics);
            }
        }

        private static bool CompoundKeepsDefault(ICompoundAssignmentOperation operation, FieldModel field, ResolvedValue value)
        {
            if (!value.Known)
            {
                return false;
            }
            if (value.StringEmpty)
            {
                return operation.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Concatenate &&
                    field.Default.Kind == "string" && field.Default.Text == "";
            }
            var actual = value.Value;
            if (actual is null)
            {
                return false;
            }
            if (field.Default.Kind == "bool" && actual is bool flag)
            {
                return operation.OperatorKind switch
                {
                    BinaryOperatorKind.Or or BinaryOperatorKind.ExclusiveOr => !flag,
                    BinaryOperatorKind.And => flag,
                    _ => false,
                };
            }
            if (field.Default.Kind is "number" or "decimal" && ModelParser.TryDecimal(actual, out var number))
            {
                return operation.OperatorKind switch
                {
                    BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Or or BinaryOperatorKind.ExclusiveOr => number == 0,
                    BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide => number == 1,
                    _ => false,
                };
            }
            return field.Default.Kind == "string" && actual is string { Length: 0 } &&
                operation.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Concatenate;
        }

        private static bool CoalescingKeepsDefault(FieldModel field, ResolvedValue value) =>
            field.Default.Kind != "null" || value.Known && value.Value is null && !value.StringEmpty;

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
                    else if (StoredTarget(leftTuple.Elements[i]) is { } assignment &&
                        !MatchesManifestDefault(assignment.Field, assignment.Property, Resolve(rightTuple.Elements[i], parameters, 0), rightTuple.Elements[i]))
                    {
                        Report(constructorType, assignment.Property, assignment.Field,
                            leftTuple.Elements[i].Syntax.GetLocation(), diagnostics);
                    }
                }
                return;
            }
            if (StoredTarget(target) is { } fallback && !fallback.Field.Required)
            {
                Report(constructorType, fallback.Property, fallback.Field, target.Syntax.GetLocation(), diagnostics);
            }
        }

        private (IPropertySymbol Property, FieldModel Field)? StoredTarget(IOperation target)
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
                return (property, field);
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
                return new ResolvedValue(true, DefaultOf(operation.Type), false);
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

        private static object? DefaultOf(ITypeSymbol? type)
        {
            if (type is null || type.IsReferenceType || type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                return null;
            }
            if (type.SpecialType == SpecialType.System_Boolean)
            {
                return false;
            }
            if (type.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Double or SpecialType.System_Single or SpecialType.System_Decimal or SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64)
            {
                return 0;
            }
            return type.TypeKind == TypeKind.Enum ? 0 : null;
        }

        private bool MatchesManifestDefault(FieldModel field, IPropertySymbol property, ResolvedValue value, IOperation? valueOperation = null)
        {
            if (field.Required)
            {
                return true;
            }
            if (!value.Known)
            {
                var origin = value.Origin ?? valueOperation;
                return origin is not null && UncomparableMayMatchDefault(field, property, origin);
            }
            if (value.StringEmpty)
            {
                return field.Default.Kind == "string" && field.Default.Text == "";
            }
            var actual = value.Value;
            if (actual is null)
            {
                return field.Nullable && field.Default.Kind == "null";
            }
            return field.Default.Kind switch
            {
                "bool" => actual is bool flag && field.Default.Text == (flag ? "true" : "false"),
                "string" => actual is string text && field.Default.Text == text,
                "number" or "decimal" => ModelParser.TryDecimal(actual, out var number) &&
                    decimal.TryParse(field.Default.Text, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var expected) && number == expected,
                "enum" => MatchesEnumDefault(field, property, actual),
                _ => false,
            };
        }

        /// <summary>
        /// A list or plain object value isn't a constant. It is certainly the default when it writes the same
        /// expression as the field's initializer, or is an empty collection or parameterless new() for an empty default.
        /// </summary>
        private bool UncomparableMayMatchDefault(FieldModel field, IPropertySymbol property, IOperation value)
        {
            if (field.Default.Kind is not ("list" or "emptyList" or "object" or "objects" or "richTextEmpty"))
            {
                return false;
            }
            var assigned = Unwrap(value).Syntax as ExpressionSyntax;
            if (assigned is null)
            {
                return false;
            }
            if (InitializerExpressionOf(property) is { } initializer && SameExpressionText(assigned, initializer))
            {
                return true;
            }
            if (IsEmptyCollection(assigned) && field.Default.Kind == "emptyList")
            {
                return true;
            }
            if (IsParameterlessNew(assigned) && field.Default.Kind is "object" or "emptyList")
            {
                return true;
            }
            return false;
        }

        private ExpressionSyntax? InitializerExpressionOf(IPropertySymbol property)
        {
            for (var at = property; at is not null; at = ModelParser.BaseFieldDeclaration(at))
            {
                var syntax = ModelParser.SyntaxIn<PropertyDeclarationSyntax>(compilation, at.DeclaringSyntaxReferences);
                if (syntax?.Initializer?.Value is { } initializer)
                {
                    return initializer;
                }
            }
            return null;
        }

        private static bool SameExpressionText(ExpressionSyntax left, ExpressionSyntax right) =>
            string.Equals(left.WithoutTrivia().NormalizeWhitespace().ToFullString(),
                right.WithoutTrivia().NormalizeWhitespace().ToFullString(), StringComparison.Ordinal);

        private static bool IsEmptyCollection(ExpressionSyntax expression) => expression switch
        {
            CollectionExpressionSyntax { Elements.Count: 0 } => true,
            ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions.Count == 0,
            ImplicitArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions.Count == 0,
            InvocationExpressionSyntax invocation => IsEmptyEnumerable(invocation) || IsMaterializedEmptyEnumerable(invocation),
            _ => false,
        };

        private static bool IsEmptyEnumerable(InvocationExpressionSyntax invocation) =>
            invocation.Expression is MemberAccessExpressionSyntax
            {
                Expression: { } owner,
                Name: GenericNameSyntax { Identifier.ValueText: "Empty" },
            } && LastName(owner) is "Array" or "Enumerable";

        private static bool IsMaterializedEmptyEnumerable(InvocationExpressionSyntax invocation) =>
            invocation.Expression is MemberAccessExpressionSyntax
            {
                Expression: { } receiver,
                Name.Identifier.ValueText: "ToArray" or "ToList",
            } && UnwrapParentheses(receiver) is InvocationExpressionSyntax inner && IsEmptyEnumerable(inner);

        private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expression)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized)
            {
                expression = parenthesized.Expression;
            }
            return expression;
        }

        private static string? LastName(ExpressionSyntax expression) => expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            AliasQualifiedNameSyntax name => name.Name.Identifier.ValueText,
            _ => null,
        };

        private static bool IsParameterlessNew(ExpressionSyntax expression) => expression switch
        {
            ImplicitObjectCreationExpressionSyntax { Initializer: null } creation => creation.ArgumentList.Arguments.Count == 0,
            ObjectCreationExpressionSyntax { Initializer: null } creation => creation.ArgumentList is null || creation.ArgumentList.Arguments.Count == 0,
            _ => false,
        };

        private static bool MatchesEnumDefault(FieldModel field, IPropertySymbol property, object value)
        {
            var type = property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                ? nullable.TypeArguments[0]
                : property.Type;
            if (type is not INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
            {
                return false;
            }
            var numeric = ModelParser.EnumValue(value);
            var member = enumType.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(m => m.IsConst && m.HasConstantValue && ModelParser.EnumValue(m.ConstantValue) == numeric);
            return member is not null && field.Default.Text == ModelParser.EnumMemberKey(member);
        }

        private static bool SameSymbol(ISymbol left, ISymbol right) =>
            SymbolEqualityComparer.Default.Equals(left.OriginalDefinition, right.OriginalDefinition);

        private static bool IsStoredFieldSymbol(IReadOnlyDictionary<string, IPropertySymbol> storedFields, IPropertySymbol property)
        {
            if (!storedFields.TryGetValue(property.Name, out var stored))
            {
                return false;
            }
            for (var at = stored; at is not null; at = at.OverriddenProperty)
            {
                if (SameSymbol(at, property))
                {
                    return true;
                }
            }
            return false;
        }

        private static void Report(string constructorType, IPropertySymbol property, FieldModel field, Location? location, List<DiagnosticInfo> diagnostics) =>
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ConstructorAssignment, location, constructorType,
                property.ContainingType?.Name ?? "", field.PropertyName));
    }
}
