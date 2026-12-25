using Microsoft.CodeAnalysis.CSharp;

namespace Aronia.Generators;

/// <summary>
/// How model names are written in generated C#: Roslyn's symbol names carry no <c>@</c>, and its display names
/// escape keywords. Generated code escapes identifiers, while file names and generated member names do not.
/// </summary>
internal static class CSharpNames
{
    /// <summary>A C# identifier as written in generated code, escaped with <c>@</c> when it is a keyword.</summary>
    public static string Identifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None
            ? "@" + name
            : name;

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
