using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Aronia.Generators;

/// <summary>A field's default value as the manifest records it.</summary>
internal sealed record FieldDefault(string Kind, string? Text, EquatableArray<FieldDefault> Items = default)
{
    public static readonly FieldDefault None = new("null", null);
    public static readonly FieldDefault EmptyRichText = new("richTextEmpty", null);
    public static readonly FieldDefault EmptyList = new("emptyList", null);

    /// <summary>A plain object at its fields' defaults (<c>= new()</c>); <see cref="Text"/> is the object type's full name.</summary>
    public static FieldDefault Object(string fullName) => new("object", fullName);

    /// <summary>A non-empty list's item defaults, in order.</summary>
    public static FieldDefault List(EquatableArray<FieldDefault> items) => items.Count == 0 ? EmptyList : new("list", null, items);
}

/// <summary>
/// Resolves what value a new instance has for a field, whether the manifest can record it, and compares assigned
/// values with it. The manifest default, generated C# default and constructor checks all ask this module.
/// </summary>
internal static class FieldDefaults
{
    public const string DefaultAttribute = "Aronia.DefaultAttribute";

    /// <summary>A field's default, what went wrong, whether the value was really read (not a C# default standing in for an unreadable base), and whether ARN0012 should advise [Default].</summary>
    internal readonly record struct Lookup(FieldDefault? Value, string? Problem, bool Read, bool AdvisesDefaultAttribute = false)
    {
        public static Lookup Found(FieldDefault? value, string? problem = null) => new(value, problem, value is not null);
        public static Lookup Unread(FieldDefault? value, string? problem = null) => new(value, problem, false);
    }

    /// <summary>One field declaration and the parsing facts default resolution asks about.</summary>
    internal readonly record struct Request(
        IPropertySymbol Property,
        FieldDeclarations.Source Source,
        Compilation Compilation,
        List<DiagnosticInfo> Diagnostics,
        PackageInfo? Package,
        ObjectModel? ObjectModel,
        EnumModel? EnumModel,
        string Accessor,
        string Kind,
        string? ItemAccessor);

    /// <summary>A value a constructor assigns, with the string-empty marker syntax resolution keeps apart from null.</summary>
    internal sealed record ResolvedValue(bool Known, object? Value, bool StringEmpty, IOperation? Origin = null)
    {
        public static readonly ResolvedValue Unknown = new(false, null, false);
    }

    /// <summary>
    /// Reads a field's default from the most derived declaration. Its getter is classified first: its own backing field
    /// takes its initializer or the C# default, a getter returning only <c>base.X</c> takes the base declaration's
    /// default through every level, and any other getter takes only its own <c>[Default]</c>. A source-less declaration
    /// keeps its effective <c>[Default]</c>, else the C# default, and is never read; a base's default is read only when
    /// its source or <c>[Default]</c> makes it visible.
    /// </summary>
    public static Lookup Resolve(Request request)
    {
        var property = request.Property;
        var source = request.Source;
        var syntax = source.Syntax;
        var initializer = InitializerOf(property, request.Compilation);
        var positional = source.Positional;
        var hasSource = source.HasSource;
        var baseField = source.BaseField;
        var ownDefaultAttribute = property.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == DefaultAttribute);
        var effectiveDefaultAttribute = FieldDeclarations.EffectiveAttributes(property).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == DefaultAttribute);

        if (!hasSource)
        {
            if (effectiveDefaultAttribute is not null)
            {
                var fromAttribute = ResolveDefaultAttribute(request, effectiveDefaultAttribute, out var attributeProblem);
                return fromAttribute is null ? Lookup.Unread(null, attributeProblem) : Lookup.Found(fromAttribute);
            }
            if (UsesPackageMetadata(property, request.Package, syntax))
            {
                return Lookup.Found(ResolveMetadataDefault(property, request.Accessor, request.ObjectModel, request.EnumModel));
            }
            if (syntax is null && (IsEmptyListKind(request.Accessor) || request.Accessor == "list"))
            {
                // A built-in type read from metadata has no initializer to read; its lists start empty.
                return Lookup.Unread(FieldDefault.EmptyList);
            }
            return Lookup.Unread(ScalarDefault(property.Type, request.Accessor, request.EnumModel));
        }

        var getter = source.Getter;
        var cannotTakeDefault = HasNoConstantDefault(request.Accessor, request.Kind) || (ownDefaultAttribute is null && !TakesDefault(request.Accessor, request.ItemAccessor));
        switch (getter)
        {
            case FieldDeclarations.GetterKind.Backing:
                if (effectiveDefaultAttribute is not null)
                {
                    var fromAttribute = ResolveDefaultAttribute(request, effectiveDefaultAttribute, out var attributeProblem);
                    if (fromAttribute is null)
                    {
                        return Lookup.Unread(null, attributeProblem);
                    }
                    CompareDefaultWithField(request, initializer, fromAttribute);
                    return Lookup.Found(fromAttribute);
                }
                if (UsesPackageMetadata(property, request.Package, syntax))
                {
                    return Lookup.Found(ResolveMetadataDefault(property, request.Accessor, request.ObjectModel, request.EnumModel));
                }
                if (source.Setter == FieldDeclarations.SetterKind.Other)
                {
                    return UnreadableSetter(request, baseAccessor: false);
                }
                if (initializer is not null)
                {
                    return Lookup.Found(EvaluateSourceInitializer(request, initializer));
                }
                return Lookup.Found(DefaultWithoutInitializer(property, positional, request.Accessor, request.EnumModel));

            case FieldDeclarations.GetterKind.Base:
                // This property's initializer, if any, sets its own backing field, which its getter never reads.
                var baseLookup = Resolve(BaseRequest(request, baseField!));
                if (ownDefaultAttribute is not null)
                {
                    if (IsEmptyListKind(request.Kind))
                    {
                        return Lookup.Unread(null, "remove the attribute and write it as an auto-property with '= []'");
                    }
                    var fromAttribute = ResolveDefaultAttribute(request, ownDefaultAttribute, out var attributeProblem);
                    if (fromAttribute is null)
                    {
                        return Lookup.Unread(null, attributeProblem);
                    }
                    if (baseLookup.Read && baseLookup.Value is not null && !baseLookup.Value.Equals(fromAttribute))
                    {
                        request.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, property.Locations.FirstOrDefault(), property.Name,
                            "its [Default(…)] doesn't match the base field's default: change [Default] or the base field's default"));
                    }
                    return Lookup.Found(fromAttribute);
                }
                if (baseLookup.Problem is not null && IsEmptyListKind(request.Kind))
                {
                    // The base's own message speaks of the base's getter and attribute, not of this one.
                    return Lookup.Unread(null, effectiveDefaultAttribute is not null
                        ? "it inherits a [Default(…)], which this field can't have: remove the attribute from the base field, and write this one as an auto-property with '= []'"
                        : "it returns base.X, whose default can't be read: write it as an auto-property with '= []'");
                }
                if (source.Setter == FieldDeclarations.SetterKind.Other)
                {
                    return UnreadableSetter(request, baseAccessor: true);
                }
                // With what went wrong, if anything: a declaration between this one and the first must not be skipped.
                return baseLookup.Value is null && baseLookup.Problem is null && !cannotTakeDefault
                    ? baseLookup with { AdvisesDefaultAttribute = true }
                    : baseLookup;

            default:
                if (IsEmptyListKind(request.Kind))
                {
                    var advice = ownDefaultAttribute is not null || effectiveDefaultAttribute is not null
                        ? "remove the attribute and write it as an auto-property with '= []'"
                        : CanReturnBase(request, baseField)
                            ? "write it as an auto-property with '= []', or return base.X"
                            : "write it as an auto-property with '= []'";
                    return Lookup.Unread(null,
                        $"its getter doesn't only return its own backing field or the base field, so the default can't be read here: {advice}");
                }
                // For a kind that can't take [Default], asking for one is no help: keep the base's default.
                if (cannotTakeDefault)
                {
                    if (baseField is not null)
                    {
                        // The nearest base declaration that has one: a declaration in between may leave it out.
                        var fromBase = Resolve(BaseRequest(request, baseField));
                        for (var next = FieldDeclarations.BaseField(baseField); fromBase.Value is null && next is not null; next = FieldDeclarations.BaseField(next))
                        {
                            fromBase = Resolve(BaseRequest(request, next));
                        }
                        return fromBase;
                    }
                    if (ownDefaultAttribute is not null)
                    {
                        ResolveDefaultAttribute(request, ownDefaultAttribute, out var attributeProblem);
                        return Lookup.Unread(null, attributeProblem);
                    }
                    return Lookup.Unread(initializer is not null
                        ? EvaluateSourceInitializer(request, initializer)
                        : DefaultWithoutInitializer(property, positional, request.Accessor, request.EnumModel));
                }
                if (ownDefaultAttribute is not null)
                {
                    var fromAttribute = ResolveDefaultAttribute(request, ownDefaultAttribute, out var attributeProblem);
                    return fromAttribute is null ? Lookup.Unread(null, attributeProblem) : Lookup.Found(fromAttribute);
                }
                return Lookup.Unread(null,
                    "its getter doesn't only return its own backing field or the base field, so the default can't be read here: add [Default(…)] on this property");
        }
    }

    /// <summary>A list whose only recorded default is the empty list: plain objects, references or components.</summary>
    private static bool IsEmptyListKind(string kindOrAccessor) => kindOrAccessor is "objects" or "refs" or "components";

    /// <summary>
    /// A setter or init accessor that does more than assign the value to the field: what an assignment writes isn't
    /// known, so no default is read here, the same as for a getter that isn't the backing field.
    /// </summary>
    private static Lookup UnreadableSetter(Request request, bool baseAccessor)
    {
        var advice = IsEmptyListKind(request.Kind)
            ? "write it as an auto-property with '= []'"
            : TakesDefault(request.Accessor, request.ItemAccessor) || request.Kind == "list"
                ? "add [Default(…)] on this property"
                : "write it as an auto-property with an initializer";
        return Lookup.Unread(null,
            $"its setter doesn't only assign its value to {(baseAccessor ? "the base field" : "its own backing field")}, so the default can't be read here: {advice}");
    }

    private static Request BaseRequest(Request request, IPropertySymbol baseField) =>
        request with { Property = baseField, Source = FieldDeclarations.SourceOf(baseField, request.Compilation) };

    /// <summary>Whether <c>return base.X</c> builds and reads a recordable default without a diagnostic.</summary>
    private static bool CanReturnBase(Request request, IPropertySymbol? baseField)
    {
        if (baseField is null || baseField.IsAbstract || !SymbolEqualityComparer.Default.Equals(baseField.Type, request.Property.Type))
        {
            return false;
        }
        var check = request with { Diagnostics = new List<DiagnosticInfo>() };
        var lookup = Resolve(BaseRequest(check, baseField));
        return lookup.Value is not null && lookup.Problem is null && check.Diagnostics.Count == 0;
    }

    /// <summary>Resolves a field's default, or adds the diagnostic that it has none and returns null.</summary>
    public static FieldDefault? ResolveField(Request request, bool required, bool clrNullable, Location? location)
    {
        var property = request.Property;
        var defaultAttribute = FieldDeclarations.EffectiveAttributes(property).FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == DefaultAttribute);
        if (defaultAttribute is not null && (required || clrNullable))
        {
            request.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, location, property.Name,
                required ? "a required field has no default" : "a nullable field's default is null"));
        }
        if (required || clrNullable)
        {
            return FieldDefault.None;
        }
        var lookup = Resolve(request);
        var resolved = lookup.Value;
        var defaultProblem = lookup.Problem;
        if (resolved is not null)
        {
            return resolved;
        }
        if (defaultProblem is not null)
        {
            request.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, location, property.Name, defaultProblem));
        }
        else if (request.Package is not null)
        {
            var owner = $"{property.ContainingType.Name}.{property.Name}";
            if (request.Package is { Metadata: false } failedPackage &&
                ModelParser.SyntaxIn<PropertyDeclarationSyntax>(request.Compilation, property.DeclaringSyntaxReferences)?.Initializer?.Value is not null)
            {
                var reason = IsEmptyListKind(request.Kind)
                    ? "a list of references, components or plain objects starts empty: write '= []'"
                    : request.Kind == "list"
                        ? "a list's initializer must be a collection expression of constants: write '= []', or the values [Default] names"
                        : request.Kind == "object"
                            ? "a plain object starts with '= new()' or '= new X()' of its own type, with no arguments or object or collection initializer"
                            : request.Kind == "richText"
                                ? "rich text has no constant initializer: make the field required or nullable"
                                : "its initializer must be a constant of the field's own type, or you can choose the value with [Default(…)] instead of an expression the compiler doesn't fold; if the value is null, make the field nullable or required";
                request.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, location, owner, failedPackage.AssemblyName, reason));
            }
            else if (request.Package is { } enumPackage && request.Kind == "enum")
            {
                request.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, location, owner, enumPackage.AssemblyName,
                    "the enum has no member with value 0 and the field has no [Default]: make it required or nullable, or mark it [Default(…)]"));
            }
            else
            {
                request.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ContentPackageError, location, owner, request.Package.AssemblyName,
                    IsEmptyListKind(request.Kind) || request.Kind == "list"
                        ? "a list field needs an initializer: a new C# instance has null, while the site records [] (write '= []')"
                        : "its default is missing: a new C# instance has no value the site can record here; write an initializer matching what the site records, or make it nullable or required"));
            }
        }
        else
        {
            var listAdvice = HasGetterBody(request)
                ? "mark it 'required', or make it an auto-property with '= []'"
                : "mark it 'required', or give it '= []'";
            request.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.NoDefault, location, property.Name,
                IsEmptyListKind(request.Kind)
                    ? listAdvice
                    : lookup.AdvisesDefaultAttribute
                        ? "mark it 'required', make it nullable, or add [Default(…)] on this property"
                        : "mark it 'required', make it nullable, or give it a constant initializer"));
        }
        return null;
    }

    /// <summary>Whether the property has a getter body, which C# doesn't allow beside an initializer.</summary>
    private static bool HasGetterBody(Request request)
    {
        if (request.Source.Syntax is not { } syntax)
        {
            return false;
        }
        return syntax.AccessorList?.Accessors.FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword)) is { Body: not null } or { ExpressionBody: not null };
    }

    /// <summary>A property's initializer. A partial property can have it on either part.</summary>
    private static ExpressionSyntax? InitializerOf(IPropertySymbol property, Compilation compilation)
    {
        foreach (var part in new[] { property, property.PartialImplementationPart, property.PartialDefinitionPart })
        {
            if (part is not null &&
                ModelParser.SyntaxIn<PropertyDeclarationSyntax>(compilation, part.DeclaringSyntaxReferences)?.Initializer?.Value is { } initializer)
            {
                return initializer;
            }
        }
        return null;
    }

    private static void CompareDefaultWithField(Request request, ExpressionSyntax? initializer, FieldDefault fromAttribute)
    {
        var property = request.Property;
        if (request.Package is not null || property.ContainingAssembly is not { } ownAssembly ||
            !SymbolEqualityComparer.Default.Equals(ownAssembly, request.Compilation.Assembly))
        {
            return;
        }
        if (initializer is not null)
        {
            var actual = EvaluateSourceInitializer(request, initializer);
            if (actual is not null && !actual.Equals(fromAttribute))
            {
                request.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, property.Locations.FirstOrDefault(), property.Name,
                    "its initializer doesn't match [Default(…)]: write the initializer to match [Default(…)] or change [Default]"));
            }
        }
        else
        {
            var csharpDefault = CSharpDefaultValue(property.Type, request.Accessor, clrNullable: false, request.EnumModel, out var csharpProblem);
            if (csharpDefault is null || !csharpDefault.Equals(fromAttribute))
            {
                var reason = request.Source.Positional
                    ? "a positional parameter has no place for an initializer: write the field as an ordinary property with an initializer matching [Default(…)]"
                    : csharpProblem is null
                        ? "its [Default(…)] doesn't match what a new C# instance has without an initializer: add an initializer or change [Default]"
                        : $"{csharpProblem}; its [Default(…)] doesn't match what a new C# instance has without an initializer, so add an initializer or change [Default]";
                request.Diagnostics.Add(DiagnosticInfo.Create(Diagnostics.DefaultAttributeMisuse, property.Locations.FirstOrDefault(), property.Name, reason));
            }
        }
    }

    /// <summary>
    /// Whether a field is read from a package's compiled assembly: there is no initializer syntax in this compilation, so the
    /// value the site records is the package's canonical one (or its <c>[Default]</c>).
    /// </summary>
    private static bool UsesPackageMetadata(IPropertySymbol property, PackageInfo? package, PropertyDeclarationSyntax? syntax)
    {
        if (package is { Metadata: true })
        {
            return true;
        }
        if (syntax is not null)
        {
            return false;
        }
        if (ModelParser.HasContentPackage(property.ContainingAssembly))
        {
            return true;
        }
        return package is { Metadata: false } &&
            property.ContainingAssembly is { } assembly &&
            !string.Equals(assembly.Name, package.AssemblyName, StringComparison.Ordinal);
    }

    private static FieldDefault? ResolveMetadataDefault(IPropertySymbol property, string accessor, ObjectModel? objectModel, EnumModel? enumModel)
    {
        if (accessor == "object")
        {
            return objectModel is not null && objectModel.Fields.All(f => !f.Required) ? FieldDefault.Object(objectModel.FullName) : null;
        }
        return FixedDefault(property.Type, accessor, enumModel);
    }

    /// <summary>The default every kind with a fixed canonical value has, before field-specific checks.</summary>
    private static FieldDefault? FixedDefault(ITypeSymbol propertyType, string accessor, EnumModel? enumModel) =>
        accessor switch
        {
            _ when IsEmptyListKind(accessor) || accessor == "list" => FieldDefault.EmptyList,
            "string" => new FieldDefault("string", ""),
            "richText" => FieldDefault.EmptyRichText,
            _ => ScalarDefault(propertyType, accessor, enumModel),
        };

    /// <summary>The default a scalar value has when it is unset or initialized by default.</summary>
    private static FieldDefault? ScalarDefault(ITypeSymbol propertyType, string accessor, EnumModel? enumModel) =>
        accessor switch
        {
            "slug" => new FieldDefault("string", ""),
            "bool" => new FieldDefault("bool", "false"),
            "int32" or "int64" or "double" => new FieldDefault("number", "0"),
            "decimal" => new FieldDefault("decimal", "0"),
            // default(TEnum) is the member with the value 0.
            "enum" => EnumDefault(propertyType, enumModel, 0m),
            _ => null,
        };

    /// <summary>The default of a field without an initializer. A positional list has no place for one, so it starts empty.</summary>
    private static FieldDefault? DefaultWithoutInitializer(IPropertySymbol property, bool positional, string accessor, EnumModel? enumModel) =>
        positional && (IsEmptyListKind(accessor) || accessor == "list")
            ? FieldDefault.EmptyList
            : ScalarDefault(property.Type, accessor, enumModel);

    /// <summary>Evaluates a source initializer a site's own type writes, or null when it isn't a simple constant the manifest can record.</summary>
    private static FieldDefault? EvaluateSourceInitializer(Request request, ExpressionSyntax initializer)
    {
        var property = request.Property;
        var accessor = request.Accessor;
        var enumModel = request.EnumModel;
        if (IsEmptyListKind(accessor) || accessor == "list")
        {
            if (IsEmptyListKind(accessor))
            {
                return accessor == "objects"
                    ? IsEmptyCollectionLiteral(initializer) ? FieldDefault.EmptyList : null
                    : initializer is CollectionExpressionSyntax { Elements.Count: 0 } ? FieldDefault.EmptyList : null;
            }
            var modelForList = ModelParser.SemanticModelOf(request.Compilation, initializer);
            if (modelForList is null)
            {
                return null;
            }
            List<ExpressionSyntax?>? elements = initializer switch
            {
                CollectionExpressionSyntax collection => collection.Elements
                    .Select(element => element is ExpressionElementSyntax expression ? expression.Expression : null).ToList(),
                ArrayCreationExpressionSyntax { Initializer: { } array } => array.Expressions.Select(expression => (ExpressionSyntax?)expression).ToList(),
                ImplicitArrayCreationExpressionSyntax { Initializer: { } array } => array.Expressions.Select(expression => (ExpressionSyntax?)expression).ToList(),
                _ => null,
            };
            if (elements is null)
            {
                return null;
            }
            var items = new List<FieldDefault>();
            foreach (var element in elements)
            {
                if (element is null)
                {
                    return null;
                }
                var itemConstant = modelForList.GetConstantValue(element);
                if (!itemConstant.HasValue || itemConstant.Value is null)
                {
                    return null;
                }
                var item = DefaultFromValue(request.ItemAccessor ?? "", itemConstant.Value, property.Type, enumModel, fromList: true, out _);
                if (item is null)
                {
                    return null;
                }
                items.Add(item);
            }
            return FieldDefault.List(items.ToEquatableArray());
        }
        if (accessor == "object")
        {
            var isNew = initializer switch
            {
                ImplicitObjectCreationExpressionSyntax { Initializer: null, ArgumentList.Arguments.Count: 0 } => true,
                ObjectCreationExpressionSyntax { Initializer: null } creation => creation.ArgumentList is null || creation.ArgumentList.Arguments.Count == 0,
                _ => false,
            };
            // Every field of the object needs a default of its own for 'new()' to be a recordable default.
            return isNew && request.ObjectModel is not null && request.ObjectModel.Fields.All(f => !f.Required)
                ? FieldDefault.Object(request.ObjectModel.FullName)
                : null;
        }

        var model = ModelParser.SemanticModelOf(request.Compilation, initializer);
        if (model is null)
        {
            return null;
        }
        var constant = model.GetConstantValue(initializer);
        if (constant.HasValue)
        {
            switch (accessor)
            {
                case "string" when constant.Value is string s:
                    return new FieldDefault("string", s);
                case "bool" when constant.Value is bool b:
                    return new FieldDefault("bool", b ? "true" : "false");
                case "int32" or "int64" when constant.Value is int or long or short or byte:
                    return new FieldDefault("number", Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                case "decimal" when constant.Value is decimal or int or long:
                    return new FieldDefault("decimal", FormatDecimal(Convert.ToDecimal(constant.Value, CultureInfo.InvariantCulture)));
                case "slug" when constant.Value is string slug:
                    return new FieldDefault("string", slug);
                case "enum" when constant.Value is not null:
                    return EnumDefault(property.Type, enumModel, EnumValue(constant.Value));
                case "double" when constant.Value is int or long or double or float:
                    var d = Convert.ToDouble(constant.Value, CultureInfo.InvariantCulture);
                    if (double.IsNaN(d) || double.IsInfinity(d))
                    {
                        return null;
                    }
                    return new FieldDefault("number", d.ToString("R", CultureInfo.InvariantCulture));
            }
            return null;
        }

        var symbol = model.GetSymbolInfo(initializer).Symbol;
        var name = symbol?.ToDisplayString();
        return (accessor, name) switch
        {
            ("richText", "Aronia.RichText.Empty") => FieldDefault.EmptyRichText,
            ("richText", { } generic) when generic.StartsWith("Aronia.RichText<", StringComparison.Ordinal) && generic.EndsWith(">.Empty", StringComparison.Ordinal) => FieldDefault.EmptyRichText,
            ("string", "string.Empty") => new FieldDefault("string", ""),
            _ => null,
        };
    }

    /// <summary>Whether <c>[Default(…)]</c> can name a value for the field: the kinds <see cref="DefaultFromValue"/> reads, and lists of them.</summary>
    private static bool TakesDefault(string accessor, string? itemAccessor) =>
        (accessor == "list" ? itemAccessor : accessor) is "string" or "slug" or "bool" or "int32" or "int64" or "double" or "decimal" or "enum";

    private static bool HasNoConstantDefault(string accessor, string kind) =>
        accessor == "object" || kind == "object" || IsEmptyListKind(kind) || IsEmptyListKind(accessor) ||
        accessor is "ref" or "component" or "richText";

    /// <summary>Reads a <c>[Default(…)]</c>: a scalar constant, or several values or an array for a list field.</summary>
    private static FieldDefault? ResolveDefaultAttribute(Request request, AttributeData attribute, out string? problem)
    {
        problem = null;
        if (request.Source.Positional && IsEmptyListKind(request.Kind))
        {
            problem = "a positional parameter has no place for an initializer: remove the attribute and write the field as an ordinary property with '= []'";
            return null;
        }
        return ResolveDefaultAttributeValue(request, attribute, out problem);
    }

    private static FieldDefault? ResolveDefaultAttributeValue(Request request, AttributeData attribute, out string? problem)
    {
        problem = null;
        if (IsEmptyListKind(request.Kind))
        {
            problem = "remove the attribute and write '= []'";
            return null;
        }
        if (HasNoConstantDefault(request.Accessor, request.Kind))
        {
            problem = "this field has no constant default to give; plain objects start from their own fields' defaults, and rich text from RichText.Empty";
            return null;
        }
        if (attribute.ConstructorArguments.Length != 1)
        {
            problem = "it needs one value";
            return null;
        }
        var argument = attribute.ConstructorArguments[0];
        if (argument.IsNull)
        {
            problem = "null isn't a default the manifest can record";
            return null;
        }
        if (request.Accessor == "list")
        {
            var items = new List<FieldDefault>();
            if (argument.Kind == TypedConstantKind.Array || argument.Type is IArrayTypeSymbol)
            {
                foreach (var element in argument.Values)
                {
                    if (DefaultFromConstant(element, request.ItemAccessor ?? "", request.Property.Type, request.EnumModel, fromList: true, out var itemProblem) is not { } item)
                    {
                        problem = itemProblem ?? "one of its items has no default the manifest can record";
                        return null;
                    }
                    items.Add(item);
                }
            }
            else if (!argument.IsNull)
            {
                if (DefaultFromConstant(argument, request.ItemAccessor ?? "", request.Property.Type, request.EnumModel, fromList: true, out var itemProblem) is not { } item)
                {
                    problem = itemProblem ?? "its value has no default the manifest can record";
                    return null;
                }
                items.Add(item);
            }
            return FieldDefault.List(items.ToEquatableArray());
        }
        if (argument.Kind == TypedConstantKind.Array || argument.Type is IArrayTypeSymbol)
        {
            problem = "a list value is for a list field";
            return null;
        }
        return DefaultFromConstant(argument, request.Accessor, request.Property.Type, request.EnumModel, fromList: false, out problem);
    }

    private static FieldDefault? DefaultFromConstant(TypedConstant constant, string accessor, ITypeSymbol fieldType, EnumModel? enumModel, bool fromList, out string? problem)
    {
        problem = null;
        if (constant.IsNull)
        {
            problem = "null isn't a default the manifest can record";
            return null;
        }
        if (accessor == "enum")
        {
            var enumType = EnumTypeOf(fieldType, fromList);
            if (enumType is not null && (constant.Kind != TypedConstantKind.Enum || constant.Type is null || !SymbolEqualityComparer.Default.Equals(constant.Type, enumType)))
            {
                problem = $"an enum field wants a member of {enumType.Name}";
                return null;
            }
        }
        return DefaultFromValue(accessor, constant.Value, fieldType, enumModel, fromList, out problem);
    }

    private static FieldDefault? DefaultFromValue(string accessor, object? value, ITypeSymbol fieldType, EnumModel? enumModel, bool fromList, out string? problem)
    {
        problem = null;
        switch (accessor)
        {
            case "string" or "slug":
                if (value is string text)
                {
                    return new FieldDefault("string", text);
                }
                problem = "a text field wants text";
                return null;
            case "bool":
                if (value is bool flag)
                {
                    return new FieldDefault("bool", flag ? "true" : "false");
                }
                problem = "a boolean field wants true or false";
                return null;
            case "int32":
                if (!TryInteger(value, out var intValue))
                {
                    problem = "a number field wants a whole number";
                    return null;
                }
                if (intValue < int.MinValue || intValue > int.MaxValue)
                {
                    problem = "the value doesn't fit an int";
                    return null;
                }
                return new FieldDefault("number", intValue.ToString(CultureInfo.InvariantCulture));
            case "int64":
                if (!TryInteger(value, out var longValue))
                {
                    problem = "a number field wants a whole number";
                    return null;
                }
                return new FieldDefault("number", longValue.ToString(CultureInfo.InvariantCulture));
            case "double":
                if (!TryDouble(value, out var doubleValue) || double.IsNaN(doubleValue) || double.IsInfinity(doubleValue))
                {
                    problem = "a number field wants a finite number";
                    return null;
                }
                return new FieldDefault("number", doubleValue.ToString("R", CultureInfo.InvariantCulture));
            case "decimal":
                decimal decimalValue;
                if (value is string decimalText)
                {
                    if (!decimal.TryParse(decimalText, NumberStyles.Float, CultureInfo.InvariantCulture, out decimalValue))
                    {
                        problem = "a decimal field wants a number such as \"1.5\"";
                        return null;
                    }
                }
                else if (!TryDecimal(value, out decimalValue))
                {
                    problem = "a decimal field wants a number";
                    return null;
                }
                return new FieldDefault("decimal", FormatDecimal(decimalValue));
            case "enum":
                var enumType = EnumTypeOf(fieldType, fromList);
                if (enumType is null)
                {
                    problem = "the enum type wasn't found";
                    return null;
                }
                var member = EnumMember(enumType, value);
                if (member is null)
                {
                    problem = $"no member of {enumType.Name} has that value";
                    return null;
                }
                return new FieldDefault("enum", EnumMemberKey(member));
            default:
                problem = "this field kind has no [Default]";
                return null;
        }
    }

    private static ITypeSymbol? EnumTypeOf(ITypeSymbol type, bool fromList)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }
        if (fromList && type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } list)
        {
            type = list.TypeArguments[0];
        }
        return type.TypeKind == TypeKind.Enum ? type : null;
    }

    private static bool TryInteger(object? value, out long result)
    {
        switch (value)
        {
            case sbyte or byte or short or ushort or int or uint or long:
                result = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                return true;
            case ulong u when u <= long.MaxValue:
                result = (long)u;
                return true;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d) && Math.Truncate(d) == d && d >= long.MinValue && d <= long.MaxValue:
                result = (long)d;
                return true;
            case decimal m when Math.Truncate(m) == m && m >= long.MinValue && m <= long.MaxValue:
                result = (long)m;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryDouble(object? value, out double result)
    {
        switch (value)
        {
            case sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal:
                result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryDecimal(object? value, out decimal result)
    {
        switch (value)
        {
            case sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal:
                try
                {
                    result = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (OverflowException)
                {
                    break;
                }
            default:
                break;
        }
        result = 0;
        return false;
    }

    public static bool IsNullOrDefault(ExpressionSyntax initializer, SemanticModel semantic, ITypeSymbol fieldType)
    {
        while (initializer is ParenthesizedExpressionSyntax parenthesized)
        {
            initializer = parenthesized.Expression;
        }
        if (initializer is LiteralExpressionSyntax literal && (literal.IsKind(SyntaxKind.NullLiteralExpression) || literal.IsKind(SyntaxKind.DefaultLiteralExpression)))
        {
            return true;
        }
        if (initializer is DefaultExpressionSyntax { Type: { } typeSyntax })
        {
            var specified = semantic.GetTypeInfo(typeSyntax).Type;
            return specified is not null && SymbolEqualityComparer.Default.Equals(specified, fieldType);
        }
        return false;
    }

    /// <summary>The default a package's field initializer must have, read with the package build's accepted forms.</summary>
    public static FieldDefault? ReadPackageInitializer(IPropertySymbol property, FieldModel field, IReadOnlyDictionary<string, EnumModel>? enums,
        ExpressionSyntax initializer, SemanticModel semantic, out string? problem)
    {
        problem = null;
        var enumModel = field.EnumName is not null && enums is { } knownEnums && knownEnums.TryGetValue(field.EnumName, out var foundEnum) ? foundEnum : null;
        if (field.Kind == "list" || IsEmptyListKind(field.Kind))
        {
            if (initializer is not CollectionExpressionSyntax collection)
            {
                problem = field.Kind == "list"
                    ? "a list's initializer must be a collection expression: write '= []', or the constants [Default] names"
                    : "a list of references, components or plain objects starts empty: write '= []'";
                return null;
            }
            if (field.Kind != "list" && collection.Elements.Count > 0)
            {
                problem = "a list of references, components or plain objects starts empty: write '= []'";
                return null;
            }
            var items = new List<FieldDefault>();
            foreach (var element in collection.Elements)
            {
                if (element is not ExpressionElementSyntax expression)
                {
                    problem = "a list's items must be constants: write '= []', or constants matching [Default]";
                    return null;
                }
                var itemConstant = semantic.GetConstantValue(expression.Expression);
                if (!itemConstant.HasValue || itemConstant.Value is null)
                {
                    problem = "each item of a list must be a constant of its item type: write '= []', or constants matching [Default]";
                    return null;
                }
                var item = DefaultFromValue(field.ItemAccessor ?? "", itemConstant.Value, property.Type, enumModel, fromList: true, out var itemProblem);
                if (item is null)
                {
                    problem = $"{itemProblem ?? "an item has no default the manifest can record"}: write '= []', or constants matching [Default]";
                    return null;
                }
                items.Add(item);
            }
            return FieldDefault.List(items.ToEquatableArray());
        }
        if (field.Kind == "richText")
        {
            var symbolName = semantic.GetSymbolInfo(initializer).Symbol?.ToDisplayString();
            if (symbolName == "Aronia.RichText.Empty" ||
                (symbolName is not null && symbolName.StartsWith("Aronia.RichText<", StringComparison.Ordinal) && symbolName.EndsWith(">.Empty", StringComparison.Ordinal)))
            {
                return FieldDefault.EmptyRichText;
            }
            problem = "rich text can't be initialized by a constant: write '= RichText.Empty', or make the field required or nullable";
            return null;
        }
        if (field.Kind == "object")
        {
            switch (initializer)
            {
                case ImplicitObjectCreationExpressionSyntax implicitNew:
                    if (implicitNew.ArgumentList.Arguments.Count > 0)
                    {
                        problem = "a plain object starts with no arguments: write '= new()'";
                        return null;
                    }
                    if (implicitNew.Initializer is not null)
                    {
                        problem = "a plain object starts without an object or collection initializer: write '= new()'";
                        return null;
                    }
                    return field.ObjectName is null ? null : FieldDefault.Object(field.ObjectName);
                case ObjectCreationExpressionSyntax created:
                    if (created.ArgumentList is { Arguments.Count: > 0 })
                    {
                        problem = "a plain object starts with no arguments: write '= new()' or '= new X()'";
                        return null;
                    }
                    if (created.Initializer is not null)
                    {
                        problem = "a plain object starts without an object or collection initializer: write '= new()' or '= new X()'";
                        return null;
                    }
                    var createdType = semantic.GetTypeInfo(created).Type;
                    if (createdType is null || !SymbolEqualityComparer.Default.Equals(createdType, property.Type))
                    {
                        var ownType = property.Type.Name;
                        problem = $"a plain object field must be created with its own type '{ownType}': write '= new {ownType}()' or '= new()'";
                        return null;
                    }
                    return field.ObjectName is null ? null : FieldDefault.Object(field.ObjectName);
                default:
                    problem = "a plain object starts with '= new()' or '= new X()' of its own type: write '= new()' or '= new X()'";
                    return null;
            }
        }
        var constant = semantic.GetConstantValue(initializer);
        if (constant.HasValue)
        {
            return constant.Value is null
                ? FieldDefault.None
                : DefaultFromValue(field.Accessor, constant.Value, property.Type, enumModel, fromList: false, out problem);
        }
        if (field.Accessor == "string" && semantic.GetSymbolInfo(initializer).Symbol?.ToDisplayString() == "string.Empty")
        {
            return new FieldDefault("string", "");
        }
        problem = "its initializer must be a constant of the field's own type, null or default: write one of those, or mark the value with [Default(…)]";
        return null;
    }

    /// <summary>The default the site records for a package field when the package declares no [Default].</summary>
    public static FieldDefault? RecordedForPackage(IPropertySymbol property, FieldModel field, IReadOnlyDictionary<string, EnumModel>? enums,
        IReadOnlyDictionary<string, ObjectModel> objects, out string? problem)
    {
        problem = null;
        var enumModel = field.EnumName is not null && enums is { } knownEnums && knownEnums.TryGetValue(field.EnumName, out var foundEnum) ? foundEnum : null;
        if (field.Accessor == "object")
        {
            var objectModel = field.ObjectName is not null && objects.TryGetValue(field.ObjectName, out var foundObject) ? foundObject : null;
            if (objectModel is not null && objectModel.Fields.All(f => !f.Required))
            {
                return FieldDefault.Object(objectModel.FullName);
            }
            problem = "the plain object has required fields, so the site records no default for it: make those fields optional, or make this field required or nullable";
            return null;
        }
        if (field.Accessor == "enum")
        {
            return EnumDefault(property.Type, enumModel, 0m);
        }
        var recorded = FixedDefault(property.Type, field.Accessor, enumModel);
        if (recorded is null)
        {
            problem = "the site can't record a default for this field: make it required or nullable, or mark it [Default(…)]";
        }
        return recorded;
    }

    /// <summary>The value a new C# instance has before any initializer, or why the manifest can't record it.</summary>
    public static FieldDefault? CSharpDefault(IPropertySymbol property, FieldModel field, IReadOnlyDictionary<string, EnumModel>? enums, out string? problem)
    {
        var enumModel = field.EnumName is not null && enums is { } knownEnums && knownEnums.TryGetValue(field.EnumName, out var found) ? found : null;
        return CSharpDefaultValue(property.Type, field.Accessor, field.ClrNullable, enumModel, out problem);
    }

    private static FieldDefault? CSharpDefaultValue(ITypeSymbol propertyType, string accessor, bool clrNullable, EnumModel? enumModel, out string? problem)
    {
        problem = null;
        if (clrNullable)
        {
            return FieldDefault.None;
        }
        switch (accessor)
        {
            case "string" or "richText" or "object" or "list" or "refs" or "components" or "objects" or "ref" or "asset" or "component" or "link" or "blob" or "json":
                problem = "a new C# instance has null for this field";
                return null;
            case "slug" or "bool" or "int32" or "int64" or "double" or "decimal" or "enum":
                var scalar = ScalarDefault(propertyType, accessor, enumModel);
                if (scalar is null)
                {
                    problem = "the enum has no member with value 0, so a new C# instance's value can't be recorded";
                }
                return scalar;
            default:
                problem = "a new C# instance's value can't be recorded as the field's default";
                return null;
        }
    }

    /// <summary>A decimal in the wire's canonical form: invariant culture, no exponent, no trailing zeros.</summary>
    public static string FormatDecimal(decimal value) =>
        value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>
    /// The numeric value of an enum member or constant as a decimal, so every underlying type fits, including
    /// <c>ulong</c> values above <see cref="long.MaxValue"/>. The generator only compares values (duplicate
    /// members, zero and constant defaults, starting content); the manifest stores member keys, not values.
    /// </summary>
    public static decimal EnumValue(object? value) =>
        Convert.ToDecimal(value, CultureInfo.InvariantCulture);

    /// <summary>The default of an enum field: the key of the member with <paramref name="value"/>, or none.</summary>
    private static FieldDefault? EnumDefault(ITypeSymbol type, EnumModel? model, decimal value)
    {
        var member = EnumMember(type, value);
        return member is null || model is null ? null : new FieldDefault("enum", EnumMemberKey(member));
    }

    private static IFieldSymbol? EnumMember(ITypeSymbol type, object? value)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }
        var numeric = EnumValue(value);
        return type.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(f => f.IsConst && f.HasConstantValue && EnumValue(f.ConstantValue) == numeric);
    }

    /// <summary>An enum member's key: its <c>[EnumKey]</c>, else its camelCase name.</summary>
    public static string EnumMemberKey(IFieldSymbol member) =>
        member.GetAttributes()
            .Where(a => a.AttributeClass?.ToDisplayString() == "Aronia.EnumKeyAttribute" && a.ConstructorArguments.Length == 1)
            .Select(a => a.ConstructorArguments[0].Value as string)
            .FirstOrDefault() ?? ModelParser.CamelCase(member.Name);

    /// <summary>The value of a <c>default</c> expression for <paramref name="type"/> as the constructor checker compares it.</summary>
    public static object? DefaultOf(ITypeSymbol? type)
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

    /// <summary>Whether a value assigned in a constructor equals the field's manifest default.</summary>
    public static bool Matches(FieldModel field, IPropertySymbol property, ResolvedValue value, IOperation? valueOperation, Compilation compilation)
    {
        if (field.Required)
        {
            return true;
        }
        if (FieldDeclarations.SourceOf(property, compilation).Setter == FieldDeclarations.SetterKind.Other)
        {
            return false;
        }
        if (!value.Known)
        {
            var origin = value.Origin ?? valueOperation;
            return origin is not null && UncomparableMayMatchDefault(field, property, origin, compilation);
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
            "number" or "decimal" => TryDecimal(actual, out var number) &&
                decimal.TryParse(field.Default.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var expected) && number == expected,
            "enum" => MatchesEnumDefault(field, property, actual),
            _ => false,
        };
    }

    /// <summary>
    /// A list or plain object value isn't a constant. It is certainly the default when it writes the same
    /// expression as the field's initializer, or is an empty collection or parameterless new() for an empty default.
    /// </summary>
    private static bool UncomparableMayMatchDefault(FieldModel field, IPropertySymbol property, IOperation value, Compilation compilation)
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
        if (InitializerExpressionOf(property, compilation) is { } initializer && SameExpressionText(assigned, initializer))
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

    private static IOperation Unwrap(IOperation operation)
    {
        while (operation is IConversionOperation { IsImplicit: true } conversion)
        {
            operation = conversion.Operand;
        }
        return operation;
    }

    private static ExpressionSyntax? InitializerExpressionOf(IPropertySymbol property, Compilation compilation)
    {
        for (var at = property; at is not null; at = FieldDeclarations.BaseField(at))
        {
            if (InitializerOf(at, compilation) is { } initializer)
            {
                return initializer;
            }
        }
        return null;
    }

    private static bool SameExpressionText(ExpressionSyntax left, ExpressionSyntax right) =>
        string.Equals(left.WithoutTrivia().NormalizeWhitespace().ToFullString(),
            right.WithoutTrivia().NormalizeWhitespace().ToFullString(), StringComparison.Ordinal);

    private static bool IsEmptyCollection(ExpressionSyntax expression) =>
        IsEmptyCollectionLiteral(expression) ||
        expression is InvocationExpressionSyntax invocation && (IsEmptyEnumerable(invocation) || IsMaterializedEmptyEnumerable(invocation));

    private static bool IsEmptyCollectionLiteral(ExpressionSyntax expression) => expression switch
    {
        CollectionExpressionSyntax { Elements.Count: 0 } => true,
        ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions.Count == 0,
        ImplicitArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions.Count == 0,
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
        var member = EnumMember(enumType, value);
        return member is not null && field.Default.Text == EnumMemberKey(member);
    }

    /// <summary>Whether a compound assignment leaves the field at its manifest default.</summary>
    public static bool CompoundKeeps(ICompoundAssignmentOperation operation, FieldModel field, ResolvedValue value)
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
        if (field.Default.Kind is "number" or "decimal" && TryDecimal(actual, out var number))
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

    /// <summary>Whether a <c>??=</c> assignment leaves the field at its manifest default.</summary>
    public static bool CoalescingKeeps(FieldModel field, ResolvedValue value) =>
        field.Default.Kind != "null" || value.Known && value.Value is null && !value.StringEmpty;

    /// <summary>The manifest JSON for a field default, with plain objects expanded to their fields' defaults.</summary>
    public static JNode Json(FieldDefault value, IReadOnlyDictionary<string, ObjectModel> objects) => value.Kind switch
    {
        "string" => new JString(value.Text!),
        "number" => new JNumber(value.Text!),
        "decimal" or "enum" => new JString(value.Text!),
        "bool" => new JBool(value.Text == "true"),
        "richTextEmpty" => new JObject()
            .Add("type", "doc")
            .Add("attrs", new JObject().Add("schemaVersion", JNumber.From(1)))
            .Add("content", new JArray([])),
        "emptyList" => new JArray([]),
        "list" => new JArray(value.Items.Select(item => (JNode)Json(item, objects))),
        "object" when objects.TryGetValue(value.Text!, out var obj) => ObjectJson(obj, objects),
        _ => JNull.Instance,
    };

    private static JObject ObjectJson(ObjectModel obj, IReadOnlyDictionary<string, ObjectModel> objects)
    {
        var result = new JObject();
        foreach (var field in obj.Fields)
        {
            result.Add(field.Key, Json(field.Default, objects));
        }
        return result;
    }

    /// <summary>Whether a list default carries items and so needs the generated list default expression.</summary>
    public static bool HasListItems(FieldDefault value) => value.Kind == "list" && value.Items.Count > 0;

    /// <summary>The C# expression for a field's default in a generated serializer.</summary>
    public static string CSharp(FieldModel field, IReadOnlyDictionary<string, EnumModel> enums) => field.Default.Kind switch
    {
        "string" when field.Accessor == "slug" => $"new global::Aronia.Slug({Literal(field.Default.Text!)})",
        "string" => Literal(field.Default.Text!),
        "bool" => field.Default.Text!,
        "number" when field.Accessor == "int64" => field.Default.Text + "L",
        "number" when field.Accessor == "double" => field.Default.Text!.Contains('.') || field.Default.Text.Contains('E') ? field.Default.Text + "d" : field.Default.Text + ".0",
        "number" => field.Default.Text!,
        "richTextEmpty" => field.TypeArgument is { } t ? $"global::Aronia.RichText<{t}>.Empty" : "global::Aronia.RichText.Empty",
        "decimal" => field.Default.Text + "m",
        "enum" => $"{field.EnumName}.{CSharpNames.Identifier(enums[field.EnumName!].Members.First(m => m.Key == field.Default.Text).Name)}",
        "emptyList" => "[]",
        "list" => ListCSharp(field, enums),
        "object" => $"new {field.Default.Text}()",
        _ => throw new InvalidOperationException(field.Default.Kind),
    };

    private static string ListCSharp(FieldModel field, IReadOnlyDictionary<string, EnumModel> enums)
    {
        if (field.Default.Items.Count == 0)
        {
            return "[]";
        }
        var itemType = field.ItemType ?? "object";
        var items = field.Default.Items.Select(item => ItemCSharp(field, item, enums));
        return "new " + itemType + "[] { " + string.Join(", ", items) + " }";
    }

    private static string ItemCSharp(FieldModel field, FieldDefault item, IReadOnlyDictionary<string, EnumModel> enums)
    {
        var accessor = field.ItemAccessor;
        return item.Kind switch
        {
            "string" when accessor == "slug" => $"new global::Aronia.Slug({Literal(item.Text!)})",
            "string" => Literal(item.Text!),
            "bool" => item.Text!,
            "number" when accessor == "int64" => item.Text + "L",
            "number" when accessor == "double" => item.Text!.Contains('.') || item.Text.Contains('E') ? item.Text + "d" : item.Text + ".0",
            "number" => item.Text!,
            "decimal" => item.Text + "m",
            "enum" => $"{field.EnumName}.{CSharpNames.Identifier(enums[field.EnumName!].Members.First(m => m.Key == item.Text).Name)}",
            _ => throw new InvalidOperationException(item.Kind),
        };
    }

    private static string Literal(string value)
    {
        var sb = new StringBuilder();
        JString.WriteString(sb, value);
        return sb.ToString();
    }
}
