using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Aronia.Generators;

/// <summary>
/// Resolves a type's field declarations: its base chain in declaration order, which property is a field, which
/// declaration it overrides or hides, the attributes inheritance leaves on it, and what its getter reads.
/// </summary>
internal static class FieldDeclarations
{
    private const string ComputedAttribute = "Aronia.ComputedAttribute";
    private const string RenamedFromAttribute = "Aronia.RenamedFromAttribute";

    public enum GetterKind
    {
        Backing,
        Base,
        Other,
    }

    /// <summary>One property declaration, with the declaration rules that apply to it.</summary>
    public readonly record struct Declaration(IPropertySymbol Symbol, bool IsRedeclarable, IPropertySymbol? BaseField)
    {
        public string Name => Symbol.Name;

        /// <summary>Whether this declaration is a field.</summary>
        public bool IsField => IsRedeclarable && FieldDeclarations.HasFieldAccessors(Symbol) && !IsComputed;

        /// <summary>Whether this declaration carries <c>[Computed]</c>.</summary>
        public bool IsComputed => FieldDeclarations.IsComputed(Symbol);

        /// <summary>The base property this declaration overrides, when C# has it override one.</summary>
        public IPropertySymbol? Overridden => Symbol.OverriddenProperty;
    }

    /// <summary>The declarations of one type in the base chain, in member order.</summary>
    public readonly record struct TypeDeclarations(INamedTypeSymbol Type, IReadOnlyList<Declaration> Declarations);

    /// <summary>A property's source declaration, its base field, and what its getter reads.</summary>
    public readonly record struct Source(PropertyDeclarationSyntax? Syntax, bool Positional, GetterKind Getter, IPropertySymbol? BaseField)
    {
        public bool HasSource => Syntax is not null || Positional;
    }

    /// <summary>
    /// Every type and its property declarations from the base type down to <paramref name="type"/>, in member order,
    /// stopping before a type when <paramref name="stop"/> says so.
    /// </summary>
    public static IReadOnlyList<TypeDeclarations> Resolve(INamedTypeSymbol type, Func<INamedTypeSymbol, bool>? stop = null)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            if (stop is not null && stop(current))
            {
                break;
            }
            chain.Add(current);
        }
        chain.Reverse();

        var result = new List<TypeDeclarations>(chain.Count);
        var fields = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
        foreach (var current in chain)
        {
            var declarations = new List<Declaration>();
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsIndexer || property.Name == "EqualityContract" || property.ExplicitInterfaceImplementations.Length > 0)
                {
                    continue;
                }
                var isRedeclarable = IsRedeclarable(property);
                var isField = isRedeclarable && HasFieldAccessors(property) && !IsComputed(property);
                fields.TryGetValue(property.Name, out var baseField);
                declarations.Add(new Declaration(property, isRedeclarable, baseField));
                if (isField)
                {
                    fields[property.Name] = property;
                }
            }
            result.Add(new TypeDeclarations(current, declarations));
        }
        return result;
    }

    /// <summary>The most derived field of each name, in the order the first declaration of each name appears.</summary>
    public static IReadOnlyList<IPropertySymbol> Fields(INamedTypeSymbol type)
    {
        var names = new List<string>();
        var fields = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
        foreach (var declared in Resolve(type).SelectMany(t => t.Declarations))
        {
            if (!declared.IsField)
            {
                continue;
            }
            if (!fields.ContainsKey(declared.Name))
            {
                names.Add(declared.Name);
            }
            fields[declared.Name] = declared.Symbol;
        }
        return names.Select(name => fields[name]).ToList();
    }

    /// <summary>The most derived field with this name, or null.</summary>
    public static IPropertySymbol? Field(INamedTypeSymbol type, string name)
    {
        IPropertySymbol? found = null;
        foreach (var declared in Resolve(type).SelectMany(t => t.Declarations))
        {
            if (declared.IsField && declared.Name == name)
            {
                found = declared.Symbol;
            }
        }
        return found;
    }

    /// <summary>Whether a property takes part in package shape and redeclaration checks.</summary>
    private static bool IsRedeclarable(IPropertySymbol property) =>
        !property.IsStatic && !property.IsIndexer && property.Name != "EqualityContract" &&
        property.ExplicitInterfaceImplementations.Length == 0;

    // EffectiveAttributes returns a property's own attributes when it or an ancestor is [Computed], so [Computed] never inherits.
    private static bool IsComputed(IPropertySymbol property) =>
        HasOwnAttribute(property, ComputedAttribute);

    /// <summary>Whether a property is declared partial, including a synthesized implementation part.</summary>
    public static bool IsPartial(IPropertySymbol property) =>
        property.PartialDefinitionPart is not null || property.PartialImplementationPart is not null ||
        property.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<PropertyDeclarationSyntax>()
            .Any(p => p.Modifiers.Any(m => m.ValueText == "partial"));

    private static bool HasFieldAccessors(IPropertySymbol property) =>
        property.DeclaredAccessibility == Accessibility.Public &&
        property.GetMethod is not null && property.SetMethod is not null &&
        property.SetMethod.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal;

    private static bool IsField(IPropertySymbol property) =>
        IsRedeclarable(property) && HasFieldAccessors(property) && !IsComputed(property);

    /// <summary>
    /// Whether a base type declares a redeclarable property with this name, stopping at the first base type
    /// <paramref name="stop"/> accepts.
    /// </summary>
    public static bool BaseDeclaresRedeclarable(INamedTypeSymbol type, string name, Func<INamedTypeSymbol, bool> stop)
    {
        for (var current = type.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            if (stop(current))
            {
                return false;
            }
            if (current.GetMembers(name).OfType<IPropertySymbol>().Any(IsRedeclarable))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The base declaration whose field a derived field overrides or redeclares, or null when there is none.</summary>
    public static IPropertySymbol? BaseField(IPropertySymbol property)
    {
        for (var current = property.ContainingType?.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var candidate in current.GetMembers(property.Name).OfType<IPropertySymbol>())
            {
                if (IsField(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    /// <summary>Whether <paramref name="property"/> is <paramref name="derived"/> or one of the declarations it overrides.</summary>
    public static bool IsOnOverrideChain(IPropertySymbol property, IPropertySymbol derived)
    {
        for (var current = derived; current is not null; current = current.OverriddenProperty)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, property.OriginalDefinition))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>A property's source declaration, partial part, positional parameter and getter classification.</summary>
    public static Source SourceOf(IPropertySymbol property, Compilation compilation)
    {
        var part = property.PartialImplementationPart ?? property;
        var syntax = SyntaxIn<PropertyDeclarationSyntax>(compilation, part.DeclaringSyntaxReferences);
        var positional = syntax is null && IsPositionalParameter(property, compilation);
        var baseField = BaseField(property);
        var getter = positional ? GetterKind.Backing : syntax is null ? GetterKind.Other : GetterKindOf(syntax, property.Name);
        if (getter == GetterKind.Base && baseField is null)
        {
            getter = GetterKind.Other;
        }
        return new Source(syntax, positional, getter, baseField);
    }

    private static bool IsPositionalParameter(IPropertySymbol property, Compilation compilation)
    {
        foreach (var reference in property.DeclaringSyntaxReferences)
        {
            var node = reference.GetSyntax();
            if (node is ParameterSyntax && compilation.SyntaxTrees.Contains(node.SyntaxTree))
            {
                return true;
            }
        }
        if (property.ContainingType is { IsRecord: true } type)
        {
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                var node = reference.GetSyntax();
                if (node is RecordDeclarationSyntax { ParameterList: { } parameters } && compilation.SyntaxTrees.Contains(node.SyntaxTree) &&
                    parameters.Parameters.Any(p => p.Identifier.ValueText == property.Name))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>What a property's getter reads: its own backing field (<c>get;</c> or <c>field</c>), only <c>base.X</c>, or something else.</summary>
    private static GetterKind GetterKindOf(PropertyDeclarationSyntax syntax, string propertyName)
    {
        var getter = syntax.AccessorList?.Accessors.FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword));
        if (getter is null)
        {
            return GetterKind.Other;
        }
        if (getter.Body is null && getter.ExpressionBody is null)
        {
            return GetterKind.Backing;
        }
        var returned = getter.ExpressionBody?.Expression as ExpressionSyntax;
        if (returned is null && getter.Body is { Statements.Count: 1 } body &&
            body.Statements[0] is ReturnStatementSyntax { Expression: { } returnedExpression })
        {
            returned = returnedExpression;
        }
        while (returned is { } wrapped)
        {
            if (wrapped is ParenthesizedExpressionSyntax parenthesized)
            {
                returned = parenthesized.Expression;
            }
            else if (wrapped is PostfixUnaryExpressionSyntax unary && unary.IsKind(SyntaxKind.SuppressNullableWarningExpression))
            {
                returned = unary.Operand;
            }
            else
            {
                break;
            }
        }
        if (returned is FieldExpressionSyntax or IdentifierNameSyntax { Identifier.ValueText: "field" })
        {
            return GetterKind.Backing;
        }
        if (returned is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax, Name.Identifier.ValueText: var name } &&
            name == propertyName)
        {
            return GetterKind.Base;
        }
        return GetterKind.Other;
    }

    /// <summary>
    /// Whether assigning a property gives it that value: its <c>init</c> or <c>set</c> has no body, or only assigns
    /// <c>value</c> (or <c>value ?? throw …</c>) to what the getter reads, or to a <c>base.X</c> of which the same holds. A
    /// property without source counts as one that does.
    /// </summary>
    public static bool StoresAssignedValue(IPropertySymbol property, Compilation compilation)
    {
        for (var current = property; current is not null; current = current.OverriddenProperty)
        {
            var syntax = SourceOf(current, compilation).Syntax;
            var setter = syntax?.AccessorList?.Accessors.FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.InitKeyword) || a.Keyword.IsKind(SyntaxKind.SetKeyword));
            if (setter is null or { Body: null, ExpressionBody: null })
            {
                return true;
            }
            if (OnlyExpression(setter) is not AssignmentExpressionSyntax assignment || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                || AssignedValue(assignment.Right) is not IdentifierNameSyntax { Identifier.ValueText: "value" })
            {
                return false;
            }
            var written = Unwrap(assignment.Left);
            if (written is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } above && above.Name.Identifier.ValueText == current.Name)
            {
                continue;
            }
            // An override may have no getter of its own; what it reads then isn't what is written here.
            var getter = syntax!.AccessorList!.Accessors.FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword));
            var read = getter is null ? null : OnlyExpression(getter);
            return written is FieldExpressionSyntax
                ? read is FieldExpressionSyntax || getter is { Body: null, ExpressionBody: null }
                : read is not null && MemberName(read) is { } name && name == MemberName(written);
        }
        return true;
    }

    /// <summary>What an assignment stores when it stores anything: <c>x</c> in <c>x ?? throw …</c>.</summary>
    private static ExpressionSyntax AssignedValue(ExpressionSyntax expression) =>
        Unwrap(expression) is BinaryExpressionSyntax { Right: ThrowExpressionSyntax } guarded && guarded.IsKind(SyntaxKind.CoalesceExpression)
            ? Unwrap(guarded.Left)
            : Unwrap(expression);

    /// <summary>The one expression an accessor's body is, if it is one.</summary>
    private static ExpressionSyntax? OnlyExpression(AccessorDeclarationSyntax accessor)
    {
        var statement = accessor.Body is { Statements.Count: 1 } body ? body.Statements[0] : null;
        var expression = accessor.ExpressionBody?.Expression ?? (statement as ExpressionStatementSyntax)?.Expression ?? (statement as ReturnStatementSyntax)?.Expression;
        return expression is null ? null : Unwrap(expression);
    }

    /// <summary>The name in <c>name</c> or <c>this.name</c>.</summary>
    private static string? MemberName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: var name } => name.Identifier.ValueText,
        _ => null,
    };

    /// <summary>An expression without its parentheses and <c>!</c>.</summary>
    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    break;
                case PostfixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                    expression = unary.Operand;
                    break;
                default:
                    return expression;
            }
        }
    }

    /// <summary>A syntax node in this compilation, and no syntax for a tree that belongs to another compilation (a compilation reference).</summary>
    private static T? SyntaxIn<T>(Compilation compilation, IEnumerable<SyntaxReference> references) where T : SyntaxNode
    {
        foreach (var reference in references)
        {
            var node = reference.GetSyntax();
            if (node is T typed && compilation.SyntaxTrees.Contains(node.SyntaxTree))
            {
                return typed;
            }
        }
        return null;
    }

    /// <summary>
    /// A property's attributes as inheritance uses them: an override of a field inherits the attributes the base declares
    /// and replaces repeated ones, except <c>[RenamedFrom]</c> which adds earlier keys. A new declaration uses only its own
    /// attributes. Computed properties use their own attributes as on main.
    /// </summary>
    public static IReadOnlyList<AttributeData> EffectiveAttributes(ISymbol symbol)
    {
        if (symbol is not IPropertySymbol property)
        {
            return symbol.GetAttributes();
        }
        var own = property.GetAttributes();
        if (own.Any(a => a.AttributeClass?.ToDisplayString() == ComputedAttribute))
        {
            return own;
        }
        var chain = new List<IPropertySymbol>();
        for (var current = property; current is not null; current = current.OverriddenProperty)
        {
            chain.Add(current);
        }
        if (chain.Count == 1)
        {
            return own;
        }
        // A computed property's attributes are its own only; an override of one inherits nothing from it.
        if (chain.Skip(1).Any(p => p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ComputedAttribute)))
        {
            return own;
        }
        List<AttributeData>? merged = null;
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var attributes = chain[i].GetAttributes();
            if (merged is null)
            {
                merged = [.. attributes];
                continue;
            }
            if (attributes.Length == 0)
            {
                continue;
            }
            var families = new HashSet<string>(StringComparer.Ordinal);
            foreach (var attribute in attributes)
            {
                if (attribute.AttributeClass is { } attributeClass)
                {
                    var family = Family(attributeClass);
                    if (family != RenamedFromAttribute)
                    {
                        families.Add(family);
                    }
                }
            }
            merged.RemoveAll(a => a.AttributeClass is { } attributeClass &&
                Family(attributeClass) is var family && family != RenamedFromAttribute && families.Contains(family));
            merged.AddRange(attributes);
        }
        return merged ?? [];
    }

    /// <summary>
    /// An attribute's family: its fully qualified name, with a generic attribute's type arguments folded into the
    /// <c>&lt;</c> prefix so its arities are one attribute, as <c>AllowComponentsAttribute&lt;A&gt;</c> and
    /// <c>AllowComponentsAttribute&lt;A, B&gt;</c> are.
    /// </summary>
    public static string Family(INamedTypeSymbol attributeClass)
    {
        var name = attributeClass.OriginalDefinition.ToDisplayString();
        if (attributeClass.Arity > 0 && name.IndexOf('<') is var lt and >= 0)
        {
            return name.Substring(0, lt + 1);
        }
        return name;
    }

    public static bool HasAttribute(ISymbol symbol, string name) =>
        EffectiveAttributes(symbol).Any(a => a.AttributeClass?.ToDisplayString() == name);

    public static bool HasOwnAttribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == name);
}
