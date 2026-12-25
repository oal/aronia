using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators;

/// <summary>
/// Checks a type's starting content JSON against its fields (ARN0042):
/// the JSON is an object, every key is a field, no references are used, values have their fields' kinds and
/// constraints (<c>MaxLength</c>, <c>MaxItems</c>), components are the field's allowed types, and rich text uses only
/// the field's allowed nodes and marks. It runs once every type is resolved, so allowed component types are known.
/// </summary>
internal static class StartingContentValidator
{
    private static readonly HashSet<string> ImpliedNodes = new(StringComparer.Ordinal)
        { "text", "listItem", "tableRow", "tableHeader", "tableCell", "component" };

    private static readonly HashSet<string> KnownNodes = new(StringComparer.Ordinal)
    {
        "doc", "paragraph", "heading", "bulletList", "orderedList", "listItem", "blockquote", "codeBlock", "horizontalRule",
        "table", "tableRow", "tableHeader", "tableCell", "hardBreak", "text", "component",
    };

    private static readonly HashSet<string> KnownMarks = new(StringComparer.Ordinal)
        { "bold", "italic", "underline", "strike", "code", "subscript", "superscript", "link" };

    /// <summary>
    /// The starting content as the manifest keeps it: component keys, list item keys and rich-text component keys removed,
    /// since each entry gets fresh ones when it is created.
    /// </summary>
    public static string Clean(TypeModel type, IReadOnlyList<TypeModel> types, IReadOnlyList<ObjectModel> objects)
    {
        if (type.StartingContent is null)
        {
            return type.StartingContent!;
        }
        try
        {
            if (JsonReader.Parse(type.StartingContent) is not JObject content)
            {
                return type.StartingContent;
            }
            var typesByKey = types.GroupBy(t => t.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var objectsByFullName = objects.GroupBy(o => o.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            void StripFields(IEnumerable<FieldModel> fields, JObject values)
            {
                foreach (var field in fields)
                {
                    if (!values.TryGet(field.Key, out var value) || value is null)
                    {
                        continue;
                    }
                    switch (field.Kind)
                    {
                        case "component" when value is JObject component:
                            StripComponent(component);
                            break;
                        case "components" when value is JArray components:
                            foreach (var item in components.Items.OfType<JObject>())
                            {
                                StripComponent(item);
                            }
                            break;
                        case "object" when value is JObject obj && field.ObjectName is { } objectName && objectsByFullName.TryGetValue(objectName, out var objectModel):
                            StripFields(objectModel.Fields, obj);
                            break;
                        case "objects" when value is JArray items && field.ObjectName is { } itemObjectName && objectsByFullName.TryGetValue(itemObjectName, out var itemObject):
                            foreach (var item in items.Items.OfType<JObject>())
                            {
                                item.Remove("key");
                                if (item.TryGet("fields", out var itemFields) && itemFields is JObject given)
                                {
                                    StripFields(itemObject.Fields, given);
                                }
                            }
                            break;
                        case "richText" when value is JObject doc:
                            StripRichText(doc);
                            break;
                    }
                }
            }

            void StripComponent(JObject component)
            {
                component.Remove("key");
                if (component.TryGet("type", out var typeNode) && typeNode is JString typeKey
                    && typesByKey.TryGetValue(typeKey.Value, out var componentType)
                    && component.TryGet("fields", out var fieldsNode) && fieldsNode is JObject fields)
                {
                    StripFields(componentType.Fields, fields);
                }
            }

            void StripRichText(JObject doc)
            {
                if (doc.TryGet("content", out var contentNode) && contentNode is JArray blocks)
                {
                    foreach (var block in blocks.Items.OfType<JObject>())
                    {
                        if (block.TryGet("type", out var typeNode) && typeNode is JString { Value: "component" }
                            && block.TryGet("attrs", out var attrsNode) && attrsNode is JObject attrs)
                        {
                            attrs.Remove("key");
                            if (attrs.TryGet("componentType", out var componentTypeNode) && componentTypeNode is JString componentKey
                                && typesByKey.TryGetValue(componentKey.Value, out var componentType)
                                && attrs.TryGet("fields", out var fieldsNode) && fieldsNode is JObject fields)
                            {
                                StripFields(componentType.Fields, fields);
                            }
                        }
                    }
                }
            }

            StripFields(type.Fields, content);
            return content.Render();
        }
        catch (FormatException)
        {
            return type.StartingContent;
        }
    }

    public static void Validate(TypeModel type, IReadOnlyList<TypeModel> types, IReadOnlyList<ObjectModel> objects, IReadOnlyList<EnumModel> enums,
        List<Diagnostic> diagnostics)
    {
        if (type.StartingContent is null)
        {
            return;
        }
        var location = type.StartingContentLocation?.ToLocation() ?? type.Location?.ToLocation();
        void Report(string path, string message)
        {
            var site = type.StartingContentSites
                .Where(s => path == s.Path || path.StartsWith(s.Path + "/", StringComparison.Ordinal))
                .OrderByDescending(s => s.Path.Length)
                .FirstOrDefault();
            diagnostics.Add(Diagnostic.Create(Diagnostics.InvalidStartingContent, site?.Location.ToLocation() ?? location, type.Name,
                path.Length == 0 ? message : $"{path}: {message}"));
        }

        if (type.Kind == "component" && !type.Standalone)
        {
            Report("", "a component type that isn't standalone can't have starting content (it lives inside entries, not as one)");
            return;
        }
        JNode parsed;
        try
        {
            parsed = JsonReader.Parse(type.StartingContent);
        }
        catch (FormatException ex)
        {
            Report("", $"the JSON {ex.Message}");
            return;
        }
        if (parsed is not JObject content)
        {
            Report("", "must be a JSON object of field values");
            return;
        }

        var typesByKey = types.GroupBy(t => t.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var objectsByFullName = objects.GroupBy(o => o.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var enumsByFullName = enums.GroupBy(e => e.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var computed = new HashSet<string>(type.Computed.Select(c => c.Key), StringComparer.Ordinal);

        foreach (var property in content.Properties)
        {
            var key = property.Key;
            var value = property.Value;
            var path = "/" + key;
            var field = type.Fields.FirstOrDefault(f => f.Key == key);
            if (field is null)
            {
                Report(path, computed.Contains(key) ? $"'{key}' is a computed value, not a field" : $"'{type.Name}' has no field '{key}'");
                continue;
            }
            if (field.Retired)
            {
                Report(path, $"'{key}' is [Retired] and can't have starting content");
                continue;
            }
            CheckField(type, field, value, path);
        }

        void CheckFields(TypeModel owner, IEnumerable<FieldModel> fields, JObject values, string pointer)
        {
            foreach (var property in values.Properties)
            {
                var key = property.Key;
                var value = property.Value;
                var path = pointer + "/" + key;
                var field = fields.FirstOrDefault(f => f.Key == key);
                if (field is null)
                {
                    Report(path, $"'{owner.Name}' has no field '{key}'");
                    continue;
                }
                if (field.Retired)
                {
                    Report(path, $"'{key}' is [Retired] and can't have starting content");
                    continue;
                }
                CheckField(owner, field, value, path);
            }
        }

        void CheckField(TypeModel owner, FieldModel field, JNode value, string path)
        {
            if (field.Kind is "ref" or "refs" or "asset" or "link" or "blob")
            {
                Report(path, $"'{field.PropertyName}' is a {field.Kind} field: references aren't supported in starting content");
                return;
            }
            if (field.BuiltIn && field.Key == "slug")
            {
                Report(path, "'slug' is the page's address, which every page makes for itself: starting content can't set it");
                return;
            }
            if (field.Unique)
            {
                Report(path, $"'{field.PropertyName}' is [Unique]: every new entry would start with the same value");
                return;
            }
            if (type.SingletonKey == field.Key)
            {
                Report(path, $"'{field.PropertyName}' is the singleton's Key: every new entry would start with the same key");
                return;
            }
            if (value is JNull)
            {
                // A draft may leave a required field empty; null is allowed where the field accepts it.
                if (!field.Required && !field.Nullable && field.Default.Kind != "null")
                {
                    Report(path, "can't be null; leave it out to keep its default");
                }
                return;
            }
            switch (field.Kind)
            {
                case "text":
                case "slug":
                {
                    if (value is not JString text)
                    {
                        Report(path, $"must be a string, for the {field.Kind} field '{field.PropertyName}'");
                        return;
                    }
                    CheckLength(field, text.Value, path);
                    break;
                }
                case "number":
                {
                    if (value is not JNumber number)
                    {
                        Report(path, $"must be a number, for the number field '{field.PropertyName}'");
                        return;
                    }
                    if (field.Format is "int32" or "int64" && (number.AsDouble != Math.Floor(number.AsDouble) || number.AsDouble < long.MinValue || number.AsDouble > long.MaxValue))
                    {
                        Report(path, "must be a whole number");
                    }
                    if (field.Minimum is { } minimum && number.AsDouble < minimum)
                    {
                        Report(path, $"is {number.Raw}; the minimum is {minimum.ToString(CultureInfo.InvariantCulture)}");
                    }
                    if (field.Maximum is { } maximum && number.AsDouble > maximum)
                    {
                        Report(path, $"is {number.Raw}; the maximum is {maximum.ToString(CultureInfo.InvariantCulture)}");
                    }
                    break;
                }
                case "decimal":
                    if (value is not (JString or JNumber))
                    {
                        Report(path, $"must be a decimal number, for the decimal field '{field.PropertyName}'");
                    }
                    else if (decimal.TryParse(value is JString decimalText ? decimalText.Value : ((JNumber)value).Raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact))
                    {
                        if (field.Minimum is { } minDecimal && exact < (decimal)minDecimal)
                        {
                            Report(path, $"is {(value is JString d ? d.Value : ((JNumber)value).Raw)}; the minimum is {minDecimal.ToString(CultureInfo.InvariantCulture)}");
                        }
                        if (field.Maximum is { } maxDecimal && exact > (decimal)maxDecimal)
                        {
                            Report(path, $"is {(value is JString d2 ? d2.Value : ((JNumber)value).Raw)}; the maximum is {maxDecimal.ToString(CultureInfo.InvariantCulture)}");
                        }
                    }
                    break;
                case "boolean":
                    if (value is not JBool)
                    {
                        Report(path, $"must be true or false, for the boolean field '{field.PropertyName}'");
                    }
                    break;
                case "date":
                case "time":
                case "instant":
                    if (value is not JString)
                    {
                        Report(path, $"must be a string, for the {field.Kind} field '{field.PropertyName}'");
                    }
                    break;
                case "enum":
                {
                    if (value is not JString member)
                    {
                        Report(path, $"must be one of the enum's keys, for the enum field '{field.PropertyName}'");
                        return;
                    }
                    if (field.EnumName is { } enumName && enumsByFullName.TryGetValue(enumName, out var enumModel)
                        && enumModel.Members.All(m => m.Key != member.Value))
                    {
                        Report(path, $"'{member.Value}' isn't one of: {string.Join(", ", enumModel.Members.Select(m => m.Key))}");
                    }
                    break;
                }
                case "geo":
                {
                    if (value is not JObject point || !point.TryGet("lat", out var lat) || lat is not JNumber latitude
                        || !point.TryGet("lng", out var lng) || lng is not JNumber longitude
                        || latitude.AsDouble is < -90 or > 90 || longitude.AsDouble is < -180 or > 180)
                    {
                        Report(path, "must be a point { \"lat\": -90 to 90, \"lng\": -180 to 180 }");
                    }
                    break;
                }
                case "json":
                    break;
                case "list":
                    CheckList(field, value, path);
                    break;
                case "richText":
                    CheckRichText(owner, field, value, path);
                    break;
                case "component":
                    CheckComponent(field, value, path);
                    break;
                case "components":
                {
                    if (value is not JArray items)
                    {
                        Report(path, "must be a list of components");
                        return;
                    }
                    if (field.MaxItems is { } maxItems && items.Count > maxItems)
                    {
                        Report(path, $"has {items.Count} items; the maximum is {maxItems}");
                    }
                    for (var i = 0; i < items.Count; i++)
                    {
                        CheckComponent(field, items[i], $"{path}/{i}");
                    }
                    break;
                }
                case "object":
                    CheckObject(field, value, path);
                    break;
                case "objects":
                {
                    if (value is not JArray items)
                    {
                        Report(path, "must be a list of { \"key\", \"fields\" } items");
                        return;
                    }
                    if (field.MaxItems is { } maxItems && items.Count > maxItems)
                    {
                        Report(path, $"has {items.Count} items; the maximum is {maxItems}");
                    }
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (items[i] is not JObject item)
                        {
                            Report($"{path}/{i}", "must be { \"key\", \"fields\" }");
                            continue;
                        }
                        if (item.TryGet("fields", out var fieldsNode) && fieldsNode is not JObject)
                        {
                            Report($"{path}/{i}/fields", "must be an object");
                            continue;
                        }
                        if (field.ObjectName is { } objectName && objectsByFullName.TryGetValue(objectName, out var objectModel)
                            && item.TryGet("fields", out var itemFields) && itemFields is JObject given)
                        {
                            CheckFields(owner, objectModel.Fields, given, $"{path}/{i}/fields");
                        }
                    }
                    break;
                }
            }
        }

        void CheckLength(FieldModel field, string text, string path)
        {
            var length = new StringInfo(text).LengthInTextElements;
            if (field.MaxLength is { } max && length > max)
            {
                Report(path, $"is {length} characters; the maximum is {max}");
            }
            if (field.MinLength is { } min && length < min)
            {
                Report(path, $"is {length} characters; the minimum is {min}");
            }
            if (field.Kind == "slug" && !SlugRule.IsValid(text))
            {
                Report(path, $"must be {SlugRule.Message}");
            }
            if (field.Pattern is { } pattern)
            {
                try
                {
                    if (!Aronia.Content.PatternEnd.IsMatch(new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)), text))
                    {
                        Report(path, $"doesn't match the pattern {pattern}");
                    }
                }
                catch (ArgumentException)
                {
                    // Invalid patterns are already ARN0013.
                }
                catch (RegexMatchTimeoutException)
                {
                    // A busy machine: publishing checks the value.
                }
            }
            if (field.Kind == "text" && field.Format is "email" or "url" or "color" && FormatProblem(field.Format, text) is { } problem)
            {
                Report(path, problem);
            }
            if (IndexesText(field) && System.Text.Encoding.UTF8.GetByteCount(text) > 2048)
            {
                Report(path, "is longer than 2 048 bytes, which a value index holds");
            }
        }

        bool IndexesText(FieldModel f) =>
            (f.Kind == "text" || f.Kind == "slug") && (f.Filterable || (f.Sortable && f.Kind != "text") || f.Key == type.SingletonKey);

        static string? FormatProblem(string format, string text) => format switch
        {
            "email" => text.IndexOf('@') is var at && at > 0 && at == text.LastIndexOf('@') && at < text.Length - 1
                && !text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) && text.IndexOf(".", at, StringComparison.Ordinal) > at + 1 && !text.EndsWith(".", StringComparison.Ordinal)
                    ? null : "isn't an email address (name@example.com)",
            "url" => Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.Host.Length > 0 && !text.Any(char.IsWhiteSpace)
                    ? null : "isn't an absolute https or http URL (https://example.com/page)",
            "color" => text.Length is 4 or 7 && text[0] == '#' && text.Skip(1).All(Uri.IsHexDigit)
                    ? null : "isn't a colour as #rgb or #rrggbb (#1a7f5a)",
            _ => null,
        };

        void CheckList(FieldModel field, JNode value, string path)
        {
            if (value is not JArray items)
            {
                Report(path, $"must be a list of {field.ItemKind} values");
                return;
            }
            if (field.MaxItems is { } maxItems && items.Count > maxItems)
            {
                Report(path, $"has {items.Count} items; the maximum is {maxItems}");
            }
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var at = $"{path}/{i}";
                if (item is JNull)
                {
                    Report(at, "can't hold null in a list");
                    continue;
                }
                switch (field.ItemKind)
                {
                    case "text" or "slug" when item is JString text:
                        CheckLength(field, text.Value, at);
                        break;
                    case "text" or "slug":
                        Report(at, $"must be a string, for the list of {field.ItemKind}");
                        break;
                    case "number":
                        if (item is not JNumber)
                        {
                            Report(at, "must be a number");
                        }
                        break;
                    case "boolean":
                        if (item is not JBool)
                        {
                            Report(at, "must be true or false");
                        }
                        break;
                    case "date" or "time" or "instant" or "decimal" or "enum" or "geo":
                        if (item is JNull)
                        {
                            Report(at, "can't hold null in a list");
                        }
                        break;
                }
                if (field.ItemKind == "enum" && item is JString member && field.EnumName is { } enumName
                    && enumsByFullName.TryGetValue(enumName, out var enumModel) && enumModel.Members.All(m => m.Key != member.Value))
                {
                    Report(at, $"'{member.Value}' isn't one of: {string.Join(", ", enumModel.Members.Select(m => m.Key))}");
                }
            }
        }

        void CheckComponent(FieldModel field, JNode value, string path)
        {
            if (value is not JObject component)
            {
                Report(path, "must be a component: { \"type\": …, \"fields\": { … } }");
                return;
            }
            if (component.Contains("ref") || component.TryGet("sys", out var sys) && sys is JObject sysObj && sysObj.Contains("ref"))
            {
                Report(path, "a shared component is a reference, and references aren't supported in starting content");
                return;
            }
            if (!component.TryGet("type", out var typeNode) || typeNode is not JString typeKey)
            {
                Report(path + "/type", "must name a component type");
                return;
            }
            if (!field.TargetKeys.Any(k => k == typeKey.Value) || !typesByKey.TryGetValue(typeKey.Value, out var componentType) || componentType.Kind != "component")
            {
                Report(path + "/type", $"doesn't allow the component type '{typeKey.Value}'; the field allows: {(field.TargetKeys.Count == 0 ? "none" : string.Join(", ", field.TargetKeys))}");
                return;
            }
            if (component.TryGet("fields", out var fieldsNode) && fieldsNode is not JObject)
            {
                Report(path + "/fields", "must be an object");
                return;
            }
            if (component.TryGet("fields", out var given) && given is JObject fields)
            {
                CheckFields(componentType, componentType.Fields, fields, path + "/fields");
            }
        }

        void CheckObject(FieldModel field, JNode value, string path)
        {
            if (value is not JObject given)
            {
                Report(path, "must be an object");
                return;
            }
            if (field.ObjectName is { } objectName && objectsByFullName.TryGetValue(objectName, out var objectModel))
            {
                CheckFields(type, objectModel.Fields, given, path);
            }
        }

        void CheckRichText(TypeModel owner, FieldModel field, JNode value, string path)
        {
            if (value is JObject wrapper && wrapper.Properties.Count == 1 && wrapper.TryGet("$markdown", out var markdown))
            {
                if (markdown is not JString md)
                {
                    Report(path + "/$markdown", "must be Markdown as a string");
                }
                else if (md.Value.Length > 200_000)
                {
                    Report(path + "/$markdown", $"is {md.Value.Length:N0} characters of Markdown; at most 200000 are taken in one value");
                }
                return;
            }
            if (value is not JObject doc)
            {
                Report(path, "must be a rich-text document: an object with \"type\": \"doc\"");
                return;
            }
            if (doc.TryGet("type", out var docType) && docType is JString t && t.Value == "doc")
            {
                if (!doc.TryGet("attrs", out var attrs) || attrs is not JObject attrsObj
                    || !attrsObj.TryGet("schemaVersion", out var version) || version is not JNumber v || v.AsDouble != 1)
                {
                    Report(path + "/attrs", "must be { \"schemaVersion\": 1 }");
                }
            }
            else
            {
                Report(path + "/type", "must have \"type\": \"doc\" at the top");
            }
            void CheckNode(JNode node, string at, bool topLevel)
            {
                if (node is not JObject obj)
                {
                    Report(at, "must be a node object");
                    return;
                }
                var nodeType = obj.TryGet("type", out var typeNode) && typeNode is JString s ? s.Value : null;
                if (nodeType is null)
                {
                    Report(at + "/type", "must be a node type");
                    return;
                }
                if (!KnownNodes.Contains(nodeType))
                {
                    Report(at, $"contains the node type '{nodeType}', which the rich-text schema doesn't allow");
                    return;
                }
                if (field.AllowDeclared && nodeType != "doc" && !ImpliedNodes.Contains(nodeType) && !field.AllowedNodes.Any(n => n == nodeType))
                {
                    Report(at, $"can't contain '{nodeType}' nodes; the field allows {(field.AllowedNodes.Count == 0 ? "no block nodes" : string.Join(", ", field.AllowedNodes))}");
                }
                if (nodeType == "component")
                {
                    if (!topLevel)
                    {
                        Report(at, "has an embedded component inside another node; components go at the top level of the document");
                        return;
                    }
                    if (obj.TryGet("attrs", out var attrsNode) && attrsNode is JObject attrs)
                    {
                        if (attrs.Contains("ref") || attrs.TryGet("sys", out var sys) && sys is JObject sysObj && sysObj.Contains("ref"))
                        {
                            Report(at + "/attrs", "a shared component is a reference, and references aren't supported in starting content");
                            return;
                        }
                        if (!attrs.TryGet("componentType", out var typeValue) || typeValue is not JString componentKey)
                        {
                            Report(at + "/attrs/componentType", "must name a component type");
                        }
                        else if (!field.TargetKeys.Any(k => k == componentKey.Value) || !typesByKey.TryGetValue(componentKey.Value, out var componentType))
                        {
                            Report(at + "/attrs/componentType", $"doesn't allow the component type '{componentKey.Value}'; the field allows: {(field.TargetKeys.Count == 0 ? "none" : string.Join(", ", field.TargetKeys))}");
                        }
                        else if (attrs.TryGet("fields", out var componentFields) && componentFields is JObject given)
                        {
                            CheckFields(componentType, componentType.Fields, given, at + "/attrs/fields");
                        }
                    }
                    else
                    {
                        Report(at + "/attrs", "a component node needs attrs { \"componentType\", \"fields\" }");
                    }
                }
                if (obj.TryGet("marks", out var marksNode))
                {
                    if (marksNode is not JArray marks)
                    {
                        Report(at + "/marks", "must be a list of marks");
                    }
                    else
                    {
                        for (var i = 0; i < marks.Count; i++)
                        {
                            var markAt = $"{at}/marks/{i}";
                            if (marks[i] is not JObject mark || !mark.TryGet("type", out var markType) || markType is not JString markKey)
                            {
                                Report(markAt, "must be a mark object with a \"type\"");
                                continue;
                            }
                            if (!KnownMarks.Contains(markKey.Value))
                            {
                                Report(markAt, $"contains the mark '{markKey.Value}', which the rich-text schema doesn't allow");
                                continue;
                            }
                            if (field.AllowDeclared && !field.AllowedMarks.Any(m => m == markKey.Value))
                            {
                                Report(markAt, $"can't contain '{markKey.Value}' marks; the field allows {(field.AllowedMarks.Count == 0 ? "no marks" : string.Join(", ", field.AllowedMarks))}");
                            }
                            if (markKey.Value == "link" && mark.TryGet("attrs", out var linkAttrs) && linkAttrs is JObject link)
                            {
                                if (link.TryGet("kind", out var kind) && kind is JString k && k.Value == "internal" || link.Contains("ref"))
                                {
                                    Report(markAt, "an internal link is a reference, and references aren't supported in starting content");
                                }
                            }
                        }
                    }
                }
                if (obj.TryGet("content", out var contentNode))
                {
                    if (contentNode is not JArray children)
                    {
                        Report(at + "/content", "must be a list of nodes");
                        return;
                    }
                    for (var i = 0; i < children.Count; i++)
                    {
                        CheckNode(children[i], $"{at}/content/{i}", topLevel: false);
                    }
                }
            }
            if (doc.TryGet("content", out var blocks) && blocks is JArray list)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    CheckNode(list[i], $"{path}/content/{i}", topLevel: true);
                }
            }
        }
    }
}
