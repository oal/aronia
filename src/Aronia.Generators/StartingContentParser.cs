using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Aronia.Generators;

/// <summary>A place in a type's starting content and where in the model it was written, for a diagnostic.</summary>
internal sealed record StartingContentSite(string Path, LocationInfo Location);

internal sealed record ParsedStartingContent(JObject? Content, LocationInfo? Location, EquatableArray<StartingContentSite> Sites);

/// <summary>
/// Reads a type's static <c>StartingContent</c> property: the builder chain's syntax through the semantic model,
/// as the route pattern is read. No model code runs at build time. Constants, collection expressions and object
/// initializers of components and plain objects become the JSON <c>entries.create</c> takes; Markdown becomes
/// <c>{ "$markdown": "…" }</c>.
/// </summary>
internal static class StartingContentParser
{
    /// <summary>The largest Markdown text one rich-text value takes (<c>Aronia.Content.Markdown.MaxLength</c>).</summary>
    private const int MaxMarkdownLength = 200_000;

    /// <summary>How deeply values may nest in C# syntax; far more than the core allows components, and keeps the walk bounded.</summary>
    private const int MaxDepth = 16;

    public static ParsedStartingContent Parse(INamedTypeSymbol type, Compilation compilation, List<FieldModel> fields, List<FieldModel> computed,
        List<DiagnosticInfo> diagnostics, bool metadata = false)
    {
        var members = type.GetMembers("StartingContent");
        var statics = members.Where(m => m.IsStatic).ToList();
        if (statics.Count == 0)
        {
            // On an abstract base it would be for no type at all. A concrete base's is that type's own, and isn't inherited.
            for (var baseType = type.BaseType; baseType is not null && baseType.SpecialType != SpecialType.System_Object; baseType = baseType.BaseType)
            {
                if (baseType.IsAbstract && baseType.GetMembers("StartingContent").FirstOrDefault(m => m.IsStatic) is { } inherited)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent,
                        inherited.Locations.FirstOrDefault() ?? type.Locations.FirstOrDefault(), type.Name,
                        $"starting content is declared on the base type '{baseType.Name}'; declare the static StartingContent property on '{type.Name}' itself"));
                    return new ParsedStartingContent(null, LocationInfo.From(inherited.Locations.FirstOrDefault() ?? type.Locations.FirstOrDefault()), default);
                }
            }
            // An instance field or property named StartingContent is just a content field.
            return new ParsedStartingContent(null, null, default);
        }
        if (type.IsAbstract)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, statics[0].Locations.FirstOrDefault(), type.Name,
                $"'{type.Name}' is abstract, so it can't be constructed and can't have starting content"));
            return new ParsedStartingContent(null, LocationInfo.From(statics[0].Locations.FirstOrDefault()), default);
        }
        var property = statics.OfType<IPropertySymbol>().FirstOrDefault(p => !p.IsIndexer && p.GetMethod is not null);
        var memberLocation = statics[0].Locations.FirstOrDefault();
        if (property is null || property.Type is not INamedTypeSymbol { IsGenericType: true } propertyType
            || propertyType.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::Aronia.StartingContent<T>"
            || !SymbolEqualityComparer.Default.Equals(propertyType.TypeArguments[0], type))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, memberLocation, type.Name,
                $"the static member 'StartingContent' must be a property of type StartingContent<{type.Name}> initialized with StartingContent.For<{type.Name}>()"));
            return new ParsedStartingContent(null, LocationInfo.From(memberLocation), default);
        }
        var settingsLocation = LocationInfo.From(property.Locations.FirstOrDefault() ?? memberLocation);
        var syntax = metadata ? null : ModelParser.SyntaxIn<PropertyDeclarationSyntax>(compilation, property.DeclaringSyntaxReferences);
        if (syntax is not null && !compilation.SyntaxTrees.Contains(syntax.SyntaxTree))
        {
            syntax = null;
        }
        var expression = syntax?.Initializer?.Value ?? syntax?.ExpressionBody?.Expression;
        if (expression is null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent,
                property.Locations.FirstOrDefault() ?? memberLocation, type.Name,
                $"the starting content of '{type.Name}' must be initialized with StartingContent.For<{type.Name}>()"));
            return new ParsedStartingContent(null, settingsLocation, default);
        }
        var model = ModelParser.SemanticModelOf(compilation, expression);
        if (model is null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, property.Locations.FirstOrDefault() ?? memberLocation, type.Name,
                $"the starting content of '{type.Name}' can't be read from another compilation"));
            return new ParsedStartingContent(null, settingsLocation, default);
        }
        var steps = new List<(string Name, InvocationExpressionSyntax Invocation)>();
        var current = expression;
        var sawFor = false;
        while (current is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } invocation)
        {
            var name = access.Name.Identifier.ValueText;
            if (name == "For")
            {
                if (model.GetSymbolInfo(invocation).Symbol is IMethodSymbol { Name: "For" } method)
                {
                    var containing = method.ContainingType?.OriginalDefinition.ToDisplayString(
                        SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");
                    var namesType = method.TypeArguments.Length == 1 && SymbolEqualityComparer.Default.Equals(method.TypeArguments[0], type);
                    if (!namesType)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, invocation.GetLocation(), type.Name,
                            $"StartingContent.For<{method.TypeArguments.FirstOrDefault()?.Name ?? "…"}>() must name '{type.Name}', the type it is declared on"));
                        return new ParsedStartingContent(null, settingsLocation, default);
                    }
                    sawFor = containing is "Aronia.StartingContent" or "Aronia.StartingContent<T>";
                }
                break;
            }
            steps.Insert(0, (name, invocation));
            current = access.Expression;
        }
        if (!sawFor)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, expression.GetLocation(), type.Name,
                $"the starting content of '{type.Name}' must start with StartingContent.For<{type.Name}>()"));
            return new ParsedStartingContent(null, settingsLocation, default);
        }

        var content = new JObject();
        var sites = new List<StartingContentSite>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, invocation) in steps)
        {
            var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
            if (name is not ("Set" or "Markdown") || method?.ContainingType?.OriginalDefinition.ToDisplayString() != "Aronia.StartingContent<T>")
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, invocation.GetLocation(), type.Name,
                    $"'.{name}(…)' isn't allowed in starting content: use .Set(field, value) or .Markdown(field, markdown)"));
                continue;
            }
            var args = invocation.ArgumentList.Arguments;
            if (args.Count != 2)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, invocation.GetLocation(), type.Name,
                    $"'.{name}' takes a field selector and a value"));
                continue;
            }
            var fieldArg = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "field") ?? args[0];
            var valueArg = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText is "value" or "markdown") ?? args[1];

            var body = SelectorBody(fieldArg.Expression, out var parameter);
            if (body is null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, fieldArg.Expression.GetLocation(), type.Name,
                    "must select a field with a lambda such as a => a.Summary"));
                continue;
            }
            if (body is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax target } access
                || target.Identifier.ValueText != parameter)
            {
                if (body is MemberAccessExpressionSyntax)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, body.GetLocation(), type.Name,
                        "must select a member directly on the lambda's own parameter, such as a => a.Summary (not a nested member or another object)"));
                    continue;
                }
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, body.GetLocation(), type.Name,
                    "must select a field with a lambda such as a => a.Summary"));
                continue;
            }
            var selected = model.GetSymbolInfo(access).Symbol as IPropertySymbol;
            if (selected is null)
            {
                // An unknown property is an error C# itself reports (CS1061); nothing to add.
                continue;
            }
            var field = fields.FirstOrDefault(f => f.PropertyName == selected.Name);
            if (field is null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, body.GetLocation(), type.Name,
                    computed.Any(c => c.PropertyName == selected.Name)
                        ? $"'{selected.Name}' is a computed value, not a field"
                        : $"'{selected.Name}' isn't a field of '{type.Name}'"));
                continue;
            }
            if (!seen.Add(field.Key))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, body.GetLocation(), type.Name,
                    $"'{field.Key}' is set more than once in the starting content"));
                continue;
            }
            var path = "/" + field.Key;
            if (name == "Markdown")
            {
                if (field.Kind != "richText")
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, fieldArg.Expression.GetLocation(), type.Name,
                        $"'.Markdown' is only for rich-text fields; '{field.Key}' is a {field.Kind} field"));
                    continue;
                }
                if (!TryConstant(model, valueArg.Expression, out var markdown) || markdown is not string text)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, valueArg.Expression.GetLocation(), type.Name,
                        $"{path}: must be a constant string of Markdown (a string, raw string or constant interpolation)"));
                    continue;
                }
                if (text.Length > MaxMarkdownLength)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, valueArg.Expression.GetLocation(), type.Name,
                        $"{path}: is {text.Length:N0} characters of Markdown; at most {MaxMarkdownLength:N0} are taken in one value"));
                    continue;
                }
                sites.Add(new StartingContentSite(path, LocationInfo.From(valueArg.Expression.GetLocation())!));
                content.Add(field.Key, new JObject().Add("$markdown", text));
                continue;
            }
            var parsed = ParseValue(type.Name, selected.Type, valueArg.Expression, path, model, compilation, diagnostics, sites, 0);
            if (parsed is not null)
            {
                content.Add(field.Key, parsed);
            }
        }
        return new ParsedStartingContent(content, settingsLocation, sites.ToEquatableArray());
    }

    /// <summary>The expression body of a selector lambda (<c>a =&gt; a.Field</c>), and its parameter's name.</summary>
    private static ExpressionSyntax? SelectorBody(ExpressionSyntax expression, out string? parameter)
    {
        parameter = null;
        switch (expression)
        {
            case SimpleLambdaExpressionSyntax { ExpressionBody: { } simpleBody } simple:
                parameter = simple.Parameter.Identifier.ValueText;
                return simpleBody;
            case ParenthesizedLambdaExpressionSyntax { ExpressionBody: { } parenBody, ParameterList.Parameters.Count: 1 } paren:
                parameter = paren.ParameterList.Parameters[0].Identifier.ValueText;
                return parenBody;
            default:
                return null;
        }
    }

    private static bool TryConstant(SemanticModel model, ExpressionSyntax expression, out object? value)
    {
        var constant = model.GetConstantValue(expression);
        if (constant.HasValue)
        {
            value = constant.Value;
            return true;
        }
        value = null;
        return false;
    }

    private static JNode? ParseValue(string typeName, ITypeSymbol targetType, ExpressionSyntax expression, string path,
        SemanticModel model, Compilation compilation, List<DiagnosticInfo> diagnostics, List<StartingContentSite> sites, int depth)
    {
        void Report(ExpressionSyntax at, string message) =>
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, at.GetLocation(), typeName, $"{path}: {message}"));

        if (depth > MaxDepth)
        {
            Report(expression, $"nests more than {MaxDepth} levels deep");
            return null;
        }
        var location = LocationInfo.From(expression.GetLocation());
        if (location is not null && sites.All(s => s.Path != path))
        {
            sites.Add(new StartingContentSite(path, location));
        }
        var unwrapped = targetType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : targetType;
        var originalName = unwrapped.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");

        // null is a value of a reference type (or a nullable value type); whether the field accepts it is checked in the validator.
        if (expression is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression })
        {
            return JNull.Instance;
        }

        // The value must convert to the FIELD's own type, not only to the inferred generic argument.
        var sourceType = model.GetTypeInfo(expression).Type;
        if (sourceType is not null && sourceType.TypeKind != TypeKind.Error && !expression.IsMissing)
        {
            var conversion = model.ClassifyConversion(expression, targetType);
            if (!conversion.IsImplicit && !conversion.IsIdentity)
            {
                Report(expression, $"must convert implicitly to '{targetType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' (the field's type)");
                return null;
            }
        }

        if (originalName is "Aronia.Ref<T>" or "Aronia.Refs<T>" or "Aronia.Asset<T>" or "Aronia.Link" or "Aronia.AssetBlob")
        {
            Report(expression, "references, assets and links aren't supported in starting content");
            return null;
        }
        if (originalName == "System.Text.Json.JsonElement")
        {
            Report(expression, "JsonElement values aren't supported in starting content");
            return null;
        }

        if (originalName is "Aronia.RichText" or "Aronia.RichText<T>")
        {
            return ParseRichText(expression, path, model, diagnostics, typeName);
        }

        if (originalName is "Aronia.Component<T>" or "Aronia.Components<T>")
        {
            if (originalName == "Aronia.Components<T>")
            {
                if (expression is not CollectionExpressionSyntax collection)
                {
                    Report(expression, "must be a collection expression, such as [new Hero { … }]");
                    return null;
                }
                var items = new List<JNode>();
                var index = 0;
                foreach (var item in collection.Elements)
                {
                    if (item is not ExpressionElementSyntax element)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, item.GetLocation(), typeName,
                            $"{path}/{index}: spread elements ('..') aren't supported in starting content; write every item"));
                        index++;
                        continue;
                    }
                    var parsed = ParseComponent(typeName, element.Expression, $"{path}/{index}", model, compilation, diagnostics, sites, depth + 1);
                    if (parsed is not null)
                    {
                        items.Add(parsed);
                    }
                    index++;
                }
                return new JArray(items);
            }
            return ParseComponent(typeName, expression, path, model, compilation, diagnostics, sites, depth + 1);
        }

        if (originalName == "System.Collections.Generic.IReadOnlyList<T>")
        {
            if (expression is not CollectionExpressionSyntax collection)
            {
                Report(expression, "must be a collection expression, such as [1, 2]");
                return null;
            }
            if (unwrapped is not INamedTypeSymbol { TypeArguments.Length: 1 } list || list.TypeArguments[0] is not { } itemType)
            {
                Report(expression, "has an unreadable item type");
                return null;
            }
            var itemName = itemType.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");
            var items = new List<JNode>();
            var index = 0;
            foreach (var element in collection.Elements)
            {
                if (element is not ExpressionElementSyntax expressionElement)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, element.GetLocation(), typeName,
                        $"{path}/{index}: spread elements ('..') aren't supported in starting content; write every item"));
                    index++;
                    continue;
                }
                var itemPath = $"{path}/{index++}";
                if (itemName is "Aronia.Ref<T>" or "Aronia.Refs<T>" or "Aronia.Asset<T>" or "Aronia.Link" or "Aronia.AssetBlob")
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, expressionElement.Expression.GetLocation(), typeName,
                        $"{itemPath}: references aren't supported in starting content"));
                    continue;
                }
                if (!IsScalarType(itemType))
                {
                    var fields = ParseObjectFields(typeName, itemType, expressionElement.Expression, itemPath, model, compilation, diagnostics, sites, depth + 1);
                    if (fields is not null)
                    {
                        items.Add(new JObject().Add("fields", fields));
                    }
                }
                else
                {
                    var item = ParseValue(typeName, itemType, expressionElement.Expression, itemPath, model, compilation, diagnostics, sites, depth + 1);
                    if (item is not null)
                    {
                        items.Add(item);
                    }
                }
            }
            return new JArray(items);
        }

        if (!IsScalarType(unwrapped))
        {
            return ParseObjectFields(typeName, unwrapped, expression, path, model, compilation, diagnostics, sites, depth + 1);
        }
        if (unwrapped is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
        {
            if (!TryConstant(model, expression, out var enumValue) || enumValue is null)
            {
                Report(expression, "must be a constant enum member (a member or a const field)");
                return null;
            }
            var enumMembers = enumType.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsConst && f.HasConstantValue).ToList();
            var member = enumMembers.FirstOrDefault(f => FieldDefaults.EnumValue(f.ConstantValue) == FieldDefaults.EnumValue(enumValue));
            if (member is null)
            {
                Report(expression, $"must be one of: {string.Join(", ", enumMembers.Select(f => $"\"{FieldDefaults.EnumMemberKey(f)}\""))}");
                return null;
            }
            return new JString(FieldDefaults.EnumMemberKey(member));
        }
        if (originalName == "Aronia.GeoPoint")
        {
            if (expression is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: { Count: 2 } args }
                && TryConstant(model, args[0].Expression, out var lat) && TryConstant(model, args[1].Expression, out var lng)
                && lat is not null && lng is not null)
            {
                try
                {
                    var latitude = Convert.ToDouble(lat, CultureInfo.InvariantCulture);
                    var longitude = Convert.ToDouble(lng, CultureInfo.InvariantCulture);
                    if (double.IsNaN(latitude) || double.IsInfinity(latitude) || double.IsNaN(longitude) || double.IsInfinity(longitude))
                    {
                        Report(expression, "must be new GeoPoint(latitude, longitude) with finite constant numbers");
                        return null;
                    }
                    return new JObject().Add("lat", JNumber.From(latitude)).Add("lng", JNumber.From(longitude));
                }
                catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
                {
                    Report(expression, "must be new GeoPoint(latitude, longitude) with constant numbers");
                    return null;
                }
            }
            Report(expression, "must be new GeoPoint(latitude, longitude) with constant numbers");
            return null;
        }
        if (originalName is "System.DateOnly" or "System.TimeOnly" or "System.DateTimeOffset")
        {
            Report(expression, $"{originalName.Substring(originalName.LastIndexOf('.') + 1)} values have no constant form the model accepts as a default");
            return null;
        }
        if (!TryConstant(model, expression, out var value))
        {
            Report(expression, "must be a constant (a string, number, boolean, enum member, const field or constant interpolation); method calls, DateTime.Now and variables can't be read at build time");
            return null;
        }
        return ConstantNode(unwrapped, originalName, expression, value, diagnostics, path);

        JNode? ConstantNode(ITypeSymbol target, string name, ExpressionSyntax at, object? value, List<DiagnosticInfo> diagnostics, string path)
        {
            if (value is null)
            {
                return JNull.Instance;
            }
            if (value is char)
            {
                Report(at, "a char isn't a starting value; write a string or a number");
                return null;
            }
            if (name == "Aronia.Slug")
            {
                if (value is string slug)
                {
                    return new JString(slug);
                }
                Report(at, "must be a constant string for the slug field");
                return null;
            }
            switch (target.SpecialType)
            {
                case SpecialType.System_String:
                    if (value is string text)
                    {
                        return new JString(text);
                    }
                    Report(at, "must be a constant string");
                    return null;
                case SpecialType.System_Boolean when value is bool flag:
                    return new JBool(flag);
                case SpecialType.System_Int32:
                {
                    long number;
                    try
                    {
                        number = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                    }
                    catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
                    {
                        Report(at, "must be a constant whole number");
                        return null;
                    }
                    if (number < int.MinValue || number > int.MaxValue)
                    {
                        Report(at, $"is {number.ToString(CultureInfo.InvariantCulture)}, outside the range of an int (-2147483648 to 2147483647)");
                        return null;
                    }
                    return new JNumber(number.ToString(CultureInfo.InvariantCulture));
                }
                case SpecialType.System_Int64:
                {
                    long number;
                    try
                    {
                        number = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                    }
                    catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
                    {
                        Report(at, "must be a constant whole number");
                        return null;
                    }
                    if (number < -9_007_199_254_740_991L || number > 9_007_199_254_740_991L)
                    {
                        Report(at, $"is {number.ToString(CultureInfo.InvariantCulture)}, outside ±9007199254740991, which JSON numbers hold exactly");
                        return null;
                    }
                    return new JNumber(number.ToString(CultureInfo.InvariantCulture));
                }
                case SpecialType.System_Int16:
                case SpecialType.System_Byte:
                case SpecialType.System_SByte:
                case SpecialType.System_UInt16:
                case SpecialType.System_UInt32:
                case SpecialType.System_UInt64:
                {
                    try
                    {
                        return new JNumber(Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                    }
                    catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
                    {
                        Report(at, "must be a constant whole number");
                        return null;
                    }
                }
                case SpecialType.System_Double:
                case SpecialType.System_Single:
                {
                    double number;
                    try
                    {
                        number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    }
                    catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
                    {
                        Report(at, "must be a constant number");
                        return null;
                    }
                    if (double.IsNaN(number) || double.IsInfinity(number))
                    {
                        Report(at, "must be a finite number");
                        return null;
                    }
                    return new JNumber(number.ToString("R", CultureInfo.InvariantCulture));
                }
                case SpecialType.System_Decimal:
                {
                    try
                    {
                        return new JString(FieldDefaults.FormatDecimal(Convert.ToDecimal(value, CultureInfo.InvariantCulture)));
                    }
                    catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
                    {
                        Report(at, "must be a constant decimal number");
                        return null;
                    }
                }
                default:
                    Report(at, $"has the type '{target.ToDisplayString()}', which starting content can't write");
                    return null;
            }
        }
    }

    private static JNode? ParseRichText(ExpressionSyntax expression, string path, SemanticModel model, List<DiagnosticInfo> diagnostics, string typeName)
    {
        void Report(ExpressionSyntax at, string message) =>
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, at.GetLocation(), typeName, $"{path}: {message}"));

        if (expression is InvocationExpressionSyntax invocation
            && invocation.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "From" }
            && model.GetSymbolInfo(invocation).Symbol is IMethodSymbol { Name: "From", ContainingType.Name: "StartingMarkdown" }
            && invocation.ArgumentList.Arguments.Count == 1
            && TryConstant(model, invocation.ArgumentList.Arguments[0].Expression, out var fromValue) && fromValue is string fromText)
        {
            if (fromText.Length > MaxMarkdownLength)
            {
                Report(invocation.ArgumentList.Arguments[0].Expression, $"is {fromText.Length:N0} characters of Markdown; at most {MaxMarkdownLength:N0} are taken in one value");
                return null;
            }
            return new JObject().Add("$markdown", fromText);
        }
        if (expression is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: { Count: 1 } arguments }
            && model.GetTypeInfo(expression).Type?.ToDisplayString() == "Aronia.StartingMarkdown"
            && TryConstant(model, arguments[0].Expression, out var newValue) && newValue is string newText)
        {
            if (newText.Length > MaxMarkdownLength)
            {
                Report(arguments[0].Expression, $"is {newText.Length:N0} characters of Markdown; at most {MaxMarkdownLength:N0} are taken in one value");
                return null;
            }
            return new JObject().Add("$markdown", newText);
        }
        Report(expression, "rich-text fields take .Markdown(field, \"…\") at the type level, or StartingMarkdown.From(\"…\") inside a component or plain object");
        return null;
    }

    private static JNode? ParseComponent(string typeName, ExpressionSyntax expression, string path, SemanticModel model,
        Compilation compilation, List<DiagnosticInfo> diagnostics, List<StartingContentSite> sites, int depth)
    {
        if (depth > MaxDepth)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, expression.GetLocation(), typeName,
                $"{path}: nests more than {MaxDepth} levels deep"));
            return null;
        }
        // A Component<T> created with its constructor wraps the component itself.
        if (expression is BaseObjectCreationExpressionSyntax wrapper
            && model.GetTypeInfo(expression).Type is INamedTypeSymbol { IsGenericType: true } wrapperType
            && wrapperType.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::Aronia.Component<T>")
        {
            if (wrapper.ArgumentList?.Arguments is { Count: >= 1 } args)
            {
                if (args.Count > 1)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, args[1].Expression.GetLocation(), typeName,
                        $"{path}: component keys aren't written in starting content; each new entry gets fresh ones"));
                    return null;
                }
                return ParseComponent(typeName, args[0].Expression, path, model, compilation, diagnostics, sites, depth + 1);
            }
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, expression.GetLocation(), typeName,
                $"{path}: must hold a component, as new Hero {{ … }}"));
            return null;
        }
        if (expression is not BaseObjectCreationExpressionSyntax)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, expression.GetLocation(), typeName,
                $"{path}: must be a component creation, such as new Hero {{ … }}"));
            return null;
        }
        var created = model.GetTypeInfo(expression).Type as INamedTypeSymbol
            ?? model.GetSymbolInfo(expression).Symbol as INamedTypeSymbol;
        if (created is null || created.TypeKind != TypeKind.Class)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, expression.GetLocation(), typeName,
                $"{path}: must be a component creation, such as new Hero {{ … }}"));
            return null;
        }
        var key = TypeKey(created);
        if (key is null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, expression.GetLocation(), typeName,
                $"{path}: '{created.Name}' isn't a component type"));
            return null;
        }
        var fields = ParseObjectFields(typeName, created, expression, path + "/fields", model, compilation, diagnostics, sites, depth + 1);
        if (fields is null)
        {
            return null;
        }
        return new JObject().Add("type", key).Add("fields", fields);
    }

    private static JNode? ParseObjectFields(string typeName, ITypeSymbol objectType, ExpressionSyntax expression, string path, SemanticModel model,
        Compilation compilation, List<DiagnosticInfo> diagnostics, List<StartingContentSite> sites, int depth)
    {
        void Report(ExpressionSyntax at, string message) =>
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidStartingContent, at.GetLocation(), typeName, $"{path}: {message}"));

        if (depth > MaxDepth)
        {
            Report(expression, $"nests more than {MaxDepth} levels deep");
            return null;
        }
        var created = model.GetTypeInfo(expression).Type as INamedTypeSymbol ?? objectType as INamedTypeSymbol;
        if (expression is not BaseObjectCreationExpressionSyntax creation || created is null)
        {
            Report(expression, $"must be a new {objectType.Name} {{ … }} object initializer");
            return null;
        }
        if (creation.ArgumentList is { Arguments.Count: > 0 })
        {
            Report(expression, $"must be a new {objectType.Name} {{ … }} object initializer, not a constructor call with arguments");
            return null;
        }
        var result = new JObject();
        if (creation.Initializer is not { } initializer)
        {
            return result;
        }
        foreach (var item in initializer.Expressions)
        {
            if (item is not AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression, Left: IdentifierNameSyntax name, Right: { } value })
            {
                Report(item, "must set a field, such as Field = value");
                continue;
            }
            var symbol = model.GetSymbolInfo(name).Symbol as IPropertySymbol;
            if (symbol is null)
            {
                Report(name, $"'{name.Identifier.ValueText}' isn't a property of '{objectType.Name}'");
                continue;
            }
            var key = ModelParser.CamelCase(symbol.Name);
            var fieldPath = path + "/" + key;
            var parsed = ParseValue(typeName, symbol.Type, value, fieldPath, model, compilation, diagnostics, sites, depth + 1);
            if (parsed is not null)
            {
                result.Add(key, parsed);
            }
        }
        return result;
    }

    /// <summary>The key of a content or component type from its declaration attribute, or null.</summary>
    private static string? TypeKey(INamedTypeSymbol type)
    {
        var attribute = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() is
            "Aronia.PageAttribute" or "Aronia.EntryAttribute" or "Aronia.ComponentAttribute" or "Aronia.AssetAttribute");
        return attribute?.ConstructorArguments.FirstOrDefault().Value as string;
    }

    private static bool IsScalarType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }
        if (type.TypeKind == TypeKind.Enum)
        {
            return true;
        }
        var name = type.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");
        if (name is "Aronia.Slug" or "Aronia.GeoPoint" or "System.DateOnly" or "System.TimeOnly" or "System.DateTimeOffset")
        {
            return true;
        }
        return type.SpecialType is SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Int32 or SpecialType.System_Int64
            or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_UInt16
            or SpecialType.System_UInt32 or SpecialType.System_UInt64 or SpecialType.System_Double or SpecialType.System_Single
            or SpecialType.System_Decimal;
    }
}
