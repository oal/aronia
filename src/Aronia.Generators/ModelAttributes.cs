using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators;

/// <summary>
/// The attribute rules a property's declaration uses: an override of a field inherits the attributes its base declares
/// and replaces repeated ones, except <c>[RenamedFrom]</c> which adds earlier keys. A new declaration uses only its own
/// attributes. Computed properties use their own attributes as on main.
/// </summary>
internal static class ModelAttributes
{
    private const string Computed = "Aronia.ComputedAttribute";
    private const string RenamedFrom = "Aronia.RenamedFromAttribute";

    public static IReadOnlyList<AttributeData> Effective(ISymbol symbol)
    {
        if (symbol is not IPropertySymbol property)
        {
            return symbol.GetAttributes();
        }
        var own = property.GetAttributes();
        if (own.Any(a => a.AttributeClass?.ToDisplayString() == Computed))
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
        if (chain.Skip(1).Any(p => p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == Computed)))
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
                    if (family != RenamedFrom)
                    {
                        families.Add(family);
                    }
                }
            }
            merged.RemoveAll(a => a.AttributeClass is { } attributeClass &&
                Family(attributeClass) is var family && family != RenamedFrom && families.Contains(family));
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
}
