using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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
    /// A type as generated C# writes it: Roslyn's fully qualified display name, with every identifier part Roslyn
    /// doesn't escape (contextual keywords such as <c>partial</c>) passed through <see cref="Identifier"/>.
    /// </summary>
    public static string FullName(ITypeSymbol type, bool includeNullableReferenceTypeModifier = false)
    {
        var format = includeNullableReferenceTypeModifier ? NullableFullyQualifiedFormat : SymbolDisplayFormat.FullyQualifiedFormat;
        var sb = new StringBuilder();
        foreach (var part in type.ToDisplayParts(format))
        {
            var text = part.ToString();
            sb.Append(IsIdentifierPart(part.Kind) && text.IndexOf('@') < 0 ? Identifier(text) : text);
        }
        return sb.ToString();
    }

    private static readonly SymbolDisplayFormat NullableFullyQualifiedFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    /// The parts of a type's display name that are declared identifiers. Keywords such as <c>int</c> and
    /// <c>global</c>, punctuation, spaces and literals are written as Roslyn gives them.
    /// </summary>
    private static bool IsIdentifierPart(SymbolDisplayPartKind kind) => kind switch
    {
        SymbolDisplayPartKind.AliasName or
        SymbolDisplayPartKind.ClassName or
        SymbolDisplayPartKind.ConstantName or
        SymbolDisplayPartKind.DelegateName or
        SymbolDisplayPartKind.EnumMemberName or
        SymbolDisplayPartKind.EnumName or
        SymbolDisplayPartKind.ErrorTypeName or
        SymbolDisplayPartKind.EventName or
        SymbolDisplayPartKind.ExtensionMethodName or
        SymbolDisplayPartKind.FieldName or
        SymbolDisplayPartKind.InterfaceName or
        SymbolDisplayPartKind.LabelName or
        SymbolDisplayPartKind.LocalName or
        SymbolDisplayPartKind.MethodName or
        SymbolDisplayPartKind.ModuleName or
        SymbolDisplayPartKind.NamespaceName or
        SymbolDisplayPartKind.ParameterName or
        SymbolDisplayPartKind.PropertyName or
        SymbolDisplayPartKind.RangeVariableName or
        SymbolDisplayPartKind.RecordClassName or
        SymbolDisplayPartKind.RecordStructName or
        SymbolDisplayPartKind.StructName or
        SymbolDisplayPartKind.TypeParameterName => true,
        _ => false,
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

    /// <summary>
    /// The file name of each of some declarations, by its exact name. The compiler compares generated file names without case, and
    /// two alike stop the whole generator, so a name no other has stays as it is, and those that are alike each get a hash of their
    /// exact name, which doesn't depend on which others there are.
    /// </summary>
    public static Dictionary<string, string> FileNames(IEnumerable<(string Exact, string Name)> declarations)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var alike in declarations.GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            var all = alike.ToList();
            foreach (var (exact, name) in all)
            {
                result[exact] = all.Count == 1 ? name : name + "_" + Hash(exact);
            }
        }
        return result;
    }

    /// <summary>FNV-1a: the same in every build, which <c>string.GetHashCode</c> isn't.</summary>
    private static string Hash(string text)
    {
        var hash = 2166136261u;
        foreach (var c in text)
        {
            hash = unchecked((hash ^ c) * 16777619u);
        }
        return hash.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
    }
}
