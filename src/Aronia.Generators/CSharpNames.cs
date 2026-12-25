using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Aronia.Generators;

/// <summary>
/// How model names are written in generated C#: Roslyn's symbol names carry no <c>@</c>, and its display names
/// escape keywords. Generated code escapes identifiers, while file names and generated member names do not.
/// </summary>
internal static class CSharpNames
{
    /// <summary>
    /// Contextual keywords SyntaxFacts does not list (it has no ValueKeyword, for example). Escaping them as well
    /// keeps generated code valid and predictable for every contextual keyword.
    /// </summary>
    private static readonly HashSet<string> ContextualKeywords = new(StringComparer.Ordinal)
    {
        "add", "alias", "and", "args", "ascending", "async", "await", "by", "descending", "dynamic", "equals", "extension",
        "field", "file", "from", "get", "global", "group", "init", "into", "join", "let", "managed", "nameof", "nint", "not",
        "notnull", "nuint", "on", "or", "orderby", "partial", "record", "remove", "required", "scoped", "select", "set",
        "unmanaged", "value", "var", "when", "where", "with", "yield",
    };

    /// <summary>A C# identifier as written in generated code, escaped with <c>@</c> when it is a keyword.</summary>
    public static string Identifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None || ContextualKeywords.Contains(name)
            ? "@" + name
            : name;

    /// <summary>A namespace as generated C# writes it: every segment escaped with <c>@</c> when it is a keyword.</summary>
    public static string Namespace(INamespaceSymbol ns)
    {
        var parts = new List<string>();
        for (var current = ns; current is { IsGlobalNamespace: false }; current = current.ContainingNamespace)
        {
            parts.Insert(0, Identifier(current.Name));
        }
        return string.Join(".", parts);
    }

    /// <summary>
    /// A type as generated C# writes it: globally qualified, every namespace and type segment escaped when it is a
    /// keyword, and built-in types as their aliases.
    /// </summary>
    public static string FullName(ITypeSymbol type, bool includeNullableReferenceTypeModifier = false)
    {
        if (type is INamedTypeSymbol nullable && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && nullable.TypeArguments.Length == 1)
        {
            return FullName(nullable.TypeArguments[0], includeNullableReferenceTypeModifier) + "?";
        }
        var text = type switch
        {
            INamedTypeSymbol named when Alias(named) is { } alias => alias,
            IArrayTypeSymbol array => FullName(array.ElementType, includeNullableReferenceTypeModifier) + "[" + new string(',', array.Rank - 1) + "]",
            IPointerTypeSymbol pointer => FullName(pointer.PointedAtType, includeNullableReferenceTypeModifier) + "*",
            ITypeParameterSymbol parameter => Identifier(parameter.Name),
            INamedTypeSymbol named => Named(named, includeNullableReferenceTypeModifier),
            _ => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
        };
        return includeNullableReferenceTypeModifier && type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated
            ? text + "?"
            : text;
    }

    private static string Named(INamedTypeSymbol type, bool includeNullableReferenceTypeModifier)
    {
        var ns = Namespace(type.ContainingNamespace);
        var containing = new List<string>();
        for (var current = type.ContainingType; current is not null; current = current.ContainingType)
        {
            containing.Insert(0, Identifier(current.Name));
        }
        containing.Add(Identifier(type.Name));
        var text = "global::" + (ns.Length > 0 ? ns + "." : "") + string.Join(".", containing);
        return type.IsGenericType
            ? text + "<" + string.Join(", ", type.TypeArguments.Select(a => FullName(a, includeNullableReferenceTypeModifier))) + ">"
            : text;
    }

    private static string? Alias(INamedTypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Object => "object",
        SpecialType.System_Void => "void",
        SpecialType.System_Boolean => "bool",
        SpecialType.System_Char => "char",
        SpecialType.System_SByte => "sbyte",
        SpecialType.System_Byte => "byte",
        SpecialType.System_Int16 => "short",
        SpecialType.System_UInt16 => "ushort",
        SpecialType.System_Int32 => "int",
        SpecialType.System_UInt32 => "uint",
        SpecialType.System_Int64 => "long",
        SpecialType.System_UInt64 => "ulong",
        SpecialType.System_Decimal => "decimal",
        SpecialType.System_Single => "float",
        SpecialType.System_Double => "double",
        SpecialType.System_String => "string",
        _ => null,
    };

    /// <summary>A type's simple name without its namespace or <c>@</c>, for generated member names.</summary>
    public static string TypeName(string fullName)
    {
        var name = fullName.Replace("global::", "");
        var dot = name.LastIndexOf('.');
        return (dot < 0 ? name : name.Substring(dot + 1)).Replace("@", "");
    }

    /// <summary>A type's full name without <c>global::</c> or <c>@</c>, for generated file names.</summary>
    public static string FileName(string fullName) => fullName.Replace("global::", "").Replace("@", "");
}
