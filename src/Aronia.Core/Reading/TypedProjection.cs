using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Serialization;
using Aronia.Storage;

namespace Aronia.Reading;

/// <summary>A projection's selected fields for one level of the model, built by analysing a selector expression.</summary>
internal sealed class SelectionPlan
{
    public Dictionary<string, ProjectionField> Fields { get; } = new(StringComparer.Ordinal);

    /// <summary>The selector reads a <c>[Computed]</c> property somewhere here (read from its stored computed value).</summary>
    public bool Computed { get; set; }

    /// <summary>Whether this or any nested frame reads a computed property.</summary>
    public bool HasComputed()
    {
        if (Computed)
        {
            return true;
        }
        foreach (var field in Fields.Values)
        {
            if (field.Inner is { } inner && inner.HasComputed())
            {
                return true;
            }
        }
        return false;
    }

    public ProjectionField Field(string key)
    {
        if (!Fields.TryGetValue(key, out var field))
        {
            field = new ProjectionField();
            Fields[key] = field;
        }
        return field;
    }
}

/// <summary>How a selector touches one field: a reference it expands, a value it reads inside, or the field alone (a stub or scalar).</summary>
internal sealed class ProjectionField
{
    /// <summary>The selector returns the field's model value (a referenced entry, plain object, object list or component) whole, so every field of it is needed.</summary>
    public bool ExpandWhole { get; set; }

    /// <summary>The selector reached through a reference's <c>Entry</c>.</summary>
    public bool ExpandReference { get; set; }

    /// <summary>Fields selected inside a reference's target, a plain object, a component, or a list of them.</summary>
    public SelectionPlan? Inner { get; private set; }

    public SelectionPlan Children() => Inner ??= new SelectionPlan();
}

/// <summary>The compiled shape of a selector: the model entry and the captured closure values it reads.</summary>
internal delegate TResult ProjectionRead<T, TResult>(T entry, object?[] captures);

/// <summary>A selector expression analysed against the model and a query's types, ready to build selections and values.</summary>
internal sealed class TypedProjection<T, TResult> where T : class
{
    private readonly ProjectionRead<T, TResult> _read;
    private readonly object?[] _captured;

    public TypedProjection(string key, SelectionPlan plan, ProjectionRead<T, TResult> read, object?[] captured)
    {
        Key = key;
        Plan = plan;
        _read = read;
        _captured = captured;
        HasComputed = plan.HasComputed();
    }

    /// <summary>The structural key of the selector (and the types it was checked against).</summary>
    public string Key { get; }

    public SelectionPlan Plan { get; }

    /// <summary>Whether any frame of the selector reads a computed property.</summary>
    public bool HasComputed { get; }

    /// <summary>Runs the compiled projection with the captured values this selector was made with.</summary>
    public TResult Read(T entry) => _read(entry, _captured);
}

internal sealed partial class ReadModel
{
    private readonly ConcurrentDictionary<string, SelectionPlan> _plans = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Delegate> _projections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Selection> _projectedSelections = new(StringComparer.Ordinal);

    /// <summary>How many selector shapes have a compiled projection cached (a bounded count).</summary>
    internal int CompiledProjectionCount => _projections.Count;

    /// <summary>
    /// Analyses and compiles a typed selector: validates what it reads, works out the fields each queried type keeps,
    /// and caches the plan and compiled projection by structural expression shape. Captured closure objects are
    /// parameters of the compiled projection, so each call supplies its own capture values while sharing the delegate.
    /// A computed property is read from its stored computed value, matching the returned document, never by reading
    /// hidden inputs into the model.
    /// </summary>
    public TypedProjection<T, TResult> Projection<T, TResult>(Expression<Func<T, TResult>> selector, IReadOnlyList<ContentTypeSchema> types) where T : class
    {
        ArgumentNullException.ThrowIfNull(selector);
        var shape = ExpressionShape.Key(selector);
        var typeKeys = string.Join(",", types.Select(t => t.Key));
        var key = $"{typeof(T).AssemblyQualifiedName}|{typeof(TResult).AssemblyQualifiedName}|{typeKeys}|{shape}";
        if (!_plans.TryGetValue(key, out var plan))
        {
            plan = new Analyser(this, types, selector.Parameters[0]).Analyse(selector);
            if (_plans.Count < MaxCompiled)
            {
                _plans.TryAdd(key, plan);
            }
        }
        var rewriter = new ProjectionRewriter();
        var body = rewriter.Visit(selector.Body)!;
        if (!_projections.TryGetValue(key, out var compiled))
        {
            var lambda = Expression.Lambda<ProjectionRead<T, TResult>>(body, selector.Parameters[0], rewriter.Captures);
            compiled = lambda.Compile();
            if (_projections.Count < MaxCompiled)
            {
                _projections.TryAdd(key, compiled);
            }
        }
        var values = rewriter.CaptureValues();
        return new TypedProjection<T, TResult>(key, plan, (ProjectionRead<T, TResult>)compiled, values);
    }

    /// <summary>Replaces computed property reads with their stored values and capture constants with array slots.</summary>
    private sealed class ProjectionRewriter : ExpressionVisitor
    {
        private readonly List<ConstantExpression> _captures = [];

        public ParameterExpression Captures { get; } = Expression.Parameter(typeof(object[]), "__captures");

        public object?[] CaptureValues()
        {
            if (_captures.Count == 0)
            {
                return [];
            }
            var values = new object?[_captures.Count];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = _captures[i].Value;
            }
            return values;
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (!ExpressionShape.IsCaptureValue(node.Value))
            {
                return node;
            }
            var slot = _captures.Count;
            _captures.Add(node);
            return Expression.Convert(Expression.ArrayIndex(Captures, Expression.Constant(slot)), node.Type);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression is not null && node.Member is PropertyInfo property && IsComputed(property))
            {
                var instance = Visit(node.Expression);
                var call = Expression.Call(s_readComputed, Expression.Convert(instance, typeof(object)), Expression.Constant(FieldKey(property.Name)));
                return Expression.Convert(call, property.PropertyType);
            }
            return base.VisitMember(node);
        }
    }

    private static readonly ConditionalWeakTable<object, IReadOnlyDictionary<string, object?>> s_computedValues = new();
    private static readonly ConcurrentDictionary<Type, IReadOnlyDictionary<string, PropertyInfo>> s_properties = new();
    private static readonly MethodInfo s_readComputed = typeof(ReadModel).GetMethod(nameof(ReadComputed), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// A property is computed when its own declaration carries <c>[Computed]</c> or, for an override, a property it
    /// overrides does: an override inherits the attributes it doesn't repeat, as the manifest reads them.
    /// </summary>
    private static bool IsComputed(PropertyInfo property)
    {
        for (var current = property; current is not null; current = OverriddenProperty(current))
        {
            if (current.IsDefined(typeof(ComputedAttribute), false))
            {
                return true;
            }
        }
        return false;
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The model's types are generated and keep their public properties.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "The model's types are generated and keep their public properties.")]
    private static PropertyInfo? OverriddenProperty(PropertyInfo property)
    {
        var getter = property.GetGetMethod(nonPublic: true);
        if (getter is null)
        {
            return null;
        }
        var root = getter.GetBaseDefinition();
        if (root == getter)
        {
            return null;
        }
        for (var at = property.DeclaringType?.BaseType; at is not null; at = at.BaseType)
        {
            var candidate = at.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .FirstOrDefault(p => p.GetGetMethod(nonPublic: true) is { } baseGetter && (baseGetter == root || baseGetter.GetBaseDefinition() == root));
            if (candidate is not null)
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>A property by its manifest key, such as <c>SEOHeadline</c> for <c>seoHeadline</c>.</summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The model's types are generated and keep their public properties.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "The model's types are generated and keep their public properties.")]
    private static PropertyInfo? PropertyOf(Type clr, string key)
    {
        var properties = s_properties.GetOrAdd(clr, static type =>
        {
            var map = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var propertyKey = FieldKey(property.Name);
                if (!map.TryGetValue(propertyKey, out var existing) || Depth(type, property.DeclaringType) < Depth(type, existing.DeclaringType))
                {
                    map[propertyKey] = property;
                }
            }
            return map;
        });
        return properties.GetValueOrDefault(key);

        static int Depth(Type type, Type? declaring)
        {
            var depth = 0;
            for (var at = type; at is not null; at = at.BaseType, depth++)
            {
                if (at == declaring)
                {
                    return depth;
                }
            }
            return int.MaxValue;
        }
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The model's types are generated and keep their public properties.")]
    private static object? ReadComputed(object? instance, string key)
    {
        if (instance is null)
        {
            return null;
        }
        if (s_computedValues.TryGetValue(instance, out var values) && values.TryGetValue(key, out var stored))
        {
            return stored;
        }
        // A value that wasn't stored (an older document, or a draft without one) evaluates from the model's own
        // visible fields; hidden fields were never handed to the model.
        var property = PropertyOf(instance.GetType(), key);
        return property?.GetValue(instance);
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The model's generated types keep their public properties.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "The model's computed properties are read by name.")]
    private static void AttachComputedValues(object instance, ContentTypeSchema type, ContentTypeSchema? read, Type clr, JsonObject stored, JsonObject fields, Reader reader)
    {
        if (type.Computed.Count == 0)
        {
            return;
        }
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in type.Computed)
        {
            var property = PropertyOf(clr, field.Key);
            if (property is null)
            {
                continue;
            }
            if (!(read?.Computed.FirstOrDefault(c => c.Key == field.Key) ?? field).Admits(reader))
            {
                // The engine left it out: no value, as REST gives none, instead of what the getter makes of the fields the reader has.
                values[field.Key] = ReadStored(field.Kind == FieldKind.List ? new JsonArray() : null, property.PropertyType);
                continue;
            }
            // Only a key the stored document actually has (including an explicit null) shadows the getter. A computed
            // property added by the code while a schema plan is pending falls back to its getter.
            if (!stored.TryGetPropertyValue(field.Key, out _))
            {
                continue;
            }
            fields.TryGetPropertyValue(field.Key, out var node);
            values[field.Key] = ReadStored(node, property.PropertyType);
        }
        if (values.Count > 0)
        {
            s_computedValues.AddOrUpdate(instance, values);
        }
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "Computed values are limited to the model generator's primitive types.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Computed values are limited to the model generator's primitive types.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Computed values are limited to the model generator's primitive and list types.")]
    private static object? ReadStored(JsonNode? node, Type targetType)
    {
        var type = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (node is null)
        {
            if (targetType != type)
            {
                return null;
            }
            if (type == typeof(int)) return 0;
            if (type == typeof(long)) return 0L;
            if (type == typeof(double)) return 0d;
            if (type == typeof(float)) return 0f;
            if (type == typeof(decimal)) return 0m;
            if (type == typeof(bool)) return false;
            if (type == typeof(DateOnly)) return default(DateOnly);
            if (type == typeof(TimeOnly)) return default(TimeOnly);
            if (type == typeof(DateTimeOffset)) return default(DateTimeOffset);
            if (type == typeof(Slug)) return default(Slug);
            if (type == typeof(GeoPoint)) return default(GeoPoint);
            if (type.IsEnum) return Enum.ToObject(type, 0);
            return null;
        }
        if (type == typeof(string))
        {
            return node.GetValue<string>();
        }
        if (type == typeof(int))
        {
            return int.Parse(node.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        }
        if (type == typeof(long))
        {
            return long.Parse(node.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        }
        if (type == typeof(double))
        {
            return double.Parse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        if (type == typeof(float))
        {
            return float.Parse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        if (type == typeof(decimal))
        {
            return FieldJson.ItemDecimal(node);
        }
        if (type == typeof(bool))
        {
            return node.GetValue<bool>();
        }
        if (type == typeof(DateOnly))
        {
            return FieldJson.ItemDate(node);
        }
        if (type == typeof(TimeOnly))
        {
            return FieldJson.ItemTime(node);
        }
        if (type == typeof(DateTimeOffset))
        {
            return FieldJson.ItemInstant(node);
        }
        if (type == typeof(Slug))
        {
            return new Slug(node.GetValue<string>());
        }
        if (type == typeof(GeoPoint))
        {
            return FieldJson.ItemGeo(node);
        }
        if (type.IsEnum)
        {
            var key = node.GetValue<string>();
            foreach (var name in Enum.GetNames(type))
            {
                var member = type.GetMember(name)[0];
                var wire = member.GetCustomAttribute<EnumKeyAttribute>()?.Key ?? JsonNamingPolicy.CamelCase.ConvertName(name);
                if (wire == key)
                {
                    return Enum.Parse(type, name);
                }
            }
            return Enum.ToObject(type, 0);
        }
        if (node is JsonArray array && (type.IsArray || type.IsGenericType))
        {
            var element = type.IsArray ? type.GetElementType()! : type.GetGenericArguments()[0];
            var items = Array.CreateInstance(element, array.Count);
            for (var i = 0; i < array.Count; i++)
            {
                items.SetValue(ReadStored(array[i], element), i);
            }
            if (type.IsArray)
            {
                return items;
            }
            var listType = typeof(List<>).MakeGenericType(element);
            var list = (System.Collections.IList)Activator.CreateInstance(listType)!;
            foreach (var item in items)
            {
                list.Add(item);
            }
            return list;
        }
        throw new InvalidOperationException($"The computed value type '{targetType.Name}' isn't supported.");
    }

    /// <summary>The engine selection a projected query reads with: its selector's fields, plus the query's and the reader's declared includes.</summary>
    public Selection SelectionForProjection<T, TResult>(SiteDefinition site, Type clr, IReadOnlyList<ContentTypeSchema> types,
        IReadOnlyList<IReadOnlyList<string>> own, ReadIncludes includes, TypedProjection<T, TResult> projection, Reader reader) where T : class
    {
        var includeKey = includes.Declared.Count == 0
            ? ""
            : string.Join(';', includes.Declared.Select(d => (d.Model.AssemblyQualifiedName ?? d.Model.FullName) + ":" + string.Join('.', d.Path)));
        var readerKey = string.Join(",", reader.Visibility.Order(StringComparer.Ordinal))
            + (reader.SeesEverything ? "|*" : "") + (reader.SeesAuthoringFields ? "|a" : "");
        var key = projection.Key + "|" + site.Id + "|" + clr.FullName + "|" + includeKey + "|" + readerKey + "|" + string.Join('|', own.Select(p => string.Join('.', p)));
        if (_projectedSelections.TryGetValue(key, out var cached))
        {
            return cached;
        }
        var selection = BuildProjected(site, clr, types, own, includes, projection.Plan, reader).Reusable();
        if (_projectedSelections.Count < MaxCompiled)
        {
            _projectedSelections.TryAdd(key, selection);
        }
        return selection;
    }

    private Selection BuildProjected(SiteDefinition site, Type clr, IReadOnlyList<ContentTypeSchema> types, IReadOnlyList<IReadOnlyList<string>> own,
        ReadIncludes includes, SelectionPlan plan, Reader reader)
    {
        foreach (var path in own)
        {
            if (types.All(t => !Starts(t, path)))
            {
                throw Bad(types[0].Manifest.Name, path, $"{types[0].Manifest.Name} has no property '{(path.Count > 0 ? path[0] : "")}'");
            }
        }
        Compiled? compiled = null;
        if (includes.Declared.Count > 0)
        {
            var readSchema = view.ReadSchema;
            if (!_compiled.TryGetValue(includes, out compiled) || compiled.Schema != readSchema)
            {
                compiled = new Compiled(readSchema);
                _compiled.AddOrUpdate(includes, compiled);
            }
        }
        var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            if (ReadType(type) is not { } read)
            {
                continue;
            }
            var fields = ConvertFields(plan, type, read, reader);
            foreach (var path in own.Where(p => Starts(type, p)))
            {
                if (Follow(type, read, path, 0, 0, type.Manifest.Name) is { } included)
                {
                    foreach (var (key, field) in included.Fields)
                    {
                        fields[key] = fields.TryGetValue(key, out var existing) ? FieldSelection.Merge(existing, field) : field;
                    }
                }
            }
            if (compiled is not null && InsideComponents(type, read, includes, 0, compiled) is { } componentIncludes)
            {
                var merged = MergeIncludes(new Selection(false, false, fields, NoFragments), componentIncludes);
                fields = new Dictionary<string, FieldSelection>(merged.Fields, StringComparer.Ordinal);
            }
            fragments[read.Key] = new Selection(false, false, fields, NoFragments);
        }
        return fragments.Count == 0
            ? new Selection(false, false, NoFields, NoFragments)
            : new Selection(false, false, NoFields, fragments);
    }

    /// <summary>
    /// Merges the component views' declared includes into a projection's selection, keeping only fields the projection
    /// selected; a whole component or object the projection returns still takes the includes it declares inside it.
    /// </summary>
    private static Selection MergeIncludes(Selection projected, Selection included)
    {
        var fields = new Dictionary<string, FieldSelection>(projected.Fields, StringComparer.Ordinal);
        foreach (var (key, field) in included.Fields)
        {
            if (projected.IncludesAll || fields.ContainsKey(key))
            {
                fields[key] = fields.TryGetValue(key, out var existing) ? MergeIncludeField(existing, field) : field;
            }
        }
        var fragments = new Dictionary<string, Selection>(projected.Fragments, StringComparer.Ordinal);
        foreach (var (key, fragment) in included.Fragments)
        {
            if (projected.IncludesAll || fragments.ContainsKey(key))
            {
                fragments[key] = fragments.TryGetValue(key, out var existing) ? MergeIncludes(existing, fragment) : fragment;
            }
        }
        return new Selection(projected.IncludesAll, projected.Sys, fields, fragments);
    }

    private static FieldSelection MergeIncludeField(FieldSelection projected, FieldSelection included)
    {
        static Selection? Both(Selection? left, Selection? right)
        {
            if (right is null)
            {
                return left;
            }
            if (left is null)
            {
                return right;
            }
            // A component view asking for a reference whole expands the target completely, as Include does.
            return ReferenceEquals(right, Selection.All) ? Selection.Merge(left, right) : MergeIncludes(left, right);
        }
        return new FieldSelection(Both(projected.Expand, included.Expand), Both(projected.Nested, included.Nested), [.. projected.Presets.Union(included.Presets, StringComparer.Ordinal)])
        {
            ComputedInput = projected.ComputedInput && included.ComputedInput,
        };
    }

    private Dictionary<string, FieldSelection> ConvertFields(SelectionPlan plan, IFieldSet code, IFieldSet read, Reader reader)
    {
        var fields = new Dictionary<string, FieldSelection>(StringComparer.Ordinal);
        var computed = new List<string>();
        foreach (var key in plan.Fields.Keys)
        {
            if (code is ContentTypeSchema codeType && codeType.FindField(key) is null && codeType.Computed.Any(c => c.Key == key))
            {
                computed.Add(key);
            }
        }
        if (computed.Count > 0 && read is ContentTypeSchema readType)
        {
            // A computed property reads its stored value when the applied schema has it, so only that value is
            // selected (plus what the selector otherwise touches). A computed property added by the code before a
            // schema plan applies has no stored value: keep the type's fields as computed inputs so its getter can
            // evaluate from the visible ones, and trimming removes them from the returned document.
            var pending = computed.Where(key => readType.Computed.All(c => c.Key != key)).ToList();
            if (pending.Count > 0)
            {
                foreach (var field in readType.Fields)
                {
                    // Never name a field this reader isn't admitted to, even as a computed input.
                    if (field.Visibility is not null && !field.Admits(reader))
                    {
                        continue;
                    }
                    fields[field.Key] = new FieldSelection(null, null, []) { ComputedInput = true };
                }
            }
            foreach (var key in computed)
            {
                if (readType.Computed.FirstOrDefault(c => c.Key == key) is { } readComputed)
                {
                    fields[readComputed.Key] = new FieldSelection(null, null, []);
                }
            }
        }
        foreach (var (key, selected) in plan.Fields)
        {
            if (computed.Contains(key))
            {
                continue;
            }
            var codeField = code.FindField(key);
            if (codeField is null)
            {
                continue;
            }
            var readField = ReadField(read, code, codeField);
            if (readField is null)
            {
                continue;
            }
            fields[readField.Key] = ConvertField(codeField, readField, selected, reader);
        }
        return fields;
    }

    /// <summary>
    /// Cuts a shaped document down to what its selection returns after a projection's model was built: computed input fields
    /// (a computed property's inputs) are removed at every level, while fields selected or added by <c>Include</c> stay
    /// (recursing into the selection's nested expansions and including the renamed aliases the shaper serves).
    /// </summary>
    public JsonObject TrimProjectedDocument(JsonObject document, IReadOnlyList<ContentTypeSchema> types, Selection selection, Reader reader)
    {
        var typeKey = (string?)document["type"]!;
        var code = types.FirstOrDefault(t => (ReadType(t)?.Key ?? t.Key) == typeKey);
        if (code is null || ReadType(code) is not { } read || document["fields"] is not JsonObject fields)
        {
            return document;
        }
        TrimFields(fields, code, read, selection.ForEntryType(typeKey!), reader);
        return document;
    }

    private void TrimFields(JsonObject values, IFieldSet code, IFieldSet read, Selection selection, Reader reader)
    {
        var codeByRead = new Dictionary<string, FieldSchema>(StringComparer.Ordinal);
        foreach (var codeField in code.Fields)
        {
            if (ReadField(read, code, codeField) is { } readField)
            {
                codeByRead[readField.Key] = codeField;
            }
        }
        var readByKey = read.Fields.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var aliases = new Dictionary<string, FieldSchema>(StringComparer.Ordinal);
        foreach (var field in read.Fields)
        {
            foreach (var alias in field.RenamedFrom)
            {
                if (read.FindField(alias) is null)
                {
                    aliases[alias] = field;
                }
            }
        }
        var nested = new List<(FieldSchema Code, FieldSchema Read, FieldSelection Chosen)>();
        foreach (var (key, _) in values.ToList())
        {
            if (aliases.ContainsKey(key))
            {
                continue;
            }
            if (readByKey.TryGetValue(key, out var readField))
            {
                var chosen = selection.Fields.TryGetValue(key, out var fieldSelection) ? fieldSelection : null;
                var visible = readField.Visibility is null || readField.Admits(reader);
                if (selection.IncludesAll ? !visible : chosen is null || chosen.ComputedInput)
                {
                    values.Remove(key);
                    continue;
                }
                if (chosen is not null && codeByRead.TryGetValue(key, out var codeField))
                {
                    nested.Add((codeField, readField, chosen));
                }
                continue;
            }
            // A computed value or another key not in the model's normal fields.
            var chosenComputed = selection.Fields.TryGetValue(key, out var computedSelection) ? computedSelection : null;
            if (!selection.IncludesAll && (chosenComputed is null || chosenComputed.ComputedInput))
            {
                values.Remove(key);
            }
        }
        foreach (var (codeField, readField, chosen) in nested)
        {
            if (!values.TryGetPropertyValue(readField.Key, out var value) || value is null)
            {
                continue;
            }
            switch (codeField.Kind)
            {
                case FieldKind.Object when (chosen.Nested ?? chosen.Expand) is { } inner && codeField.Object is { } codeObject && readField.Object is { } readObject:
                    TrimObjects(value, codeObject, readObject, inner, reader);
                    break;
                case FieldKind.Objects when (chosen.Nested ?? chosen.Expand) is { } innerObjects && codeField.Object is { } codeItem && readField.Object is { } readItem:
                    TrimObjects(value, codeItem, readItem, innerObjects, reader);
                    break;
                case FieldKind.Component or FieldKind.Components when (chosen.Nested ?? chosen.Expand) is { } innerComponent:
                    TrimComponents(value, codeField, innerComponent, reader);
                    break;
                case FieldKind.Ref or FieldKind.Refs when (chosen.Expand ?? chosen.Nested) is { } expand:
                    TrimReferences(value, codeField, expand, reader);
                    break;
            }
        }
        // Renamed fields' earlier keys are served as aliases (null for a field the selection doesn't return; a returned
        // field keeps the alias the shaper made, which is the stub it cloned before pending references were shaped).
        foreach (var (alias, owner) in aliases)
        {
            if (!values.ContainsKey(alias))
            {
                continue;
            }
            if (owner.Visibility is not null && !owner.Admits(reader))
            {
                values.Remove(alias);
                continue;
            }
            var returned = values.ContainsKey(owner.Key)
                && (selection.IncludesAll
                    || (selection.Fields.TryGetValue(owner.Key, out var chosen) && !chosen.ComputedInput));
            if (!returned)
            {
                values[alias] = null;
            }
        }
    }

    private void TrimObjects(JsonNode value, IFieldSet code, IFieldSet read, Selection selection, Reader reader)
    {
        if (value is JsonObject obj)
        {
            TrimFields(obj, code, read, selection, reader);
        }
        else if (value is JsonArray items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                if (item["fields"] is JsonObject itemFields)
                {
                    TrimFields(itemFields, code, read, selection, reader);
                }
            }
        }
    }

    private void TrimReferences(JsonNode value, FieldSchema codeField, Selection selection, Reader reader)
    {
        if (value is JsonArray list)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                TrimReference(item, codeField, selection, reader);
            }
        }
        else if (value is JsonObject entry)
        {
            TrimReference(entry, codeField, selection, reader);
        }
    }

    private void TrimReference(JsonObject entry, FieldSchema codeField, Selection selection, Reader reader)
    {
        if (entry["type"] is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var typeKey) || entry["fields"] is not JsonObject fields)
        {
            return;
        }
        foreach (var key in codeField.Targets)
        {
            if (Code.FindType(key) is { } codeTarget && (ReadType(codeTarget)?.Key ?? codeTarget.Key) == typeKey)
            {
                TrimFields(fields, codeTarget, ReadType(codeTarget) ?? codeTarget, selection.ForEntryType(typeKey), reader);
                return;
            }
        }
    }

    private void TrimComponents(JsonNode value, FieldSchema codeField, Selection selection, Reader reader)
    {
        if (value is JsonArray items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                TrimComponent(item, codeField, selection, reader);
            }
        }
        else if (value is JsonObject item)
        {
            TrimComponent(item, codeField, selection, reader);
        }
    }

    private void TrimComponent(JsonObject component, FieldSchema codeField, Selection selection, Reader reader)
    {
        if (component["type"] is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var typeKey)
            || component["fields"] is not JsonObject fields)
        {
            return;
        }
        foreach (var key in codeField.Components)
        {
            if (Code.FindType(key) is { } codeComponent && (ReadType(codeComponent)?.Key ?? codeComponent.Key) == typeKey)
            {
                TrimFields(fields, codeComponent, ReadType(codeComponent) ?? codeComponent, selection.ForComponent(typeKey), reader);
                return;
            }
        }
    }

    private FieldSelection ConvertField(FieldSchema codeField, FieldSchema readField, ProjectionField selected, Reader reader)
    {
        var inner = selected.Inner is { Fields.Count: > 0 } nested ? nested : null;
        switch (codeField.Kind)
        {
            case FieldKind.Ref or FieldKind.Refs:
                if (selected.ExpandWhole)
                {
                    var targets = TargetSelection(codeField, inner, whole: true, reader);
                    return new FieldSelection(targets, targets, []);
                }
                if (selected.ExpandReference && inner is null)
                {
                    return new FieldSelection(Selection.All, Selection.All, []);
                }
                if (inner is not null)
                {
                    var targets = TargetSelection(codeField, inner, whole: false, reader);
                    return new FieldSelection(targets, targets, []);
                }
                return new FieldSelection(null, null, []);
            case FieldKind.Object when inner is not null && codeField.Object is { } codeObject && readField.Object is { } readObject:
            {
                var fields = ConvertFields(inner, codeObject, readObject, reader);
                var target = new Selection(selected.ExpandWhole, false, fields, NoFragments);
                return new FieldSelection(target, target, []);
            }
            case FieldKind.Objects when inner is not null && codeField.Object is { } codeObject && readField.Object is { } readObject:
            {
                var fields = ConvertFields(inner, codeObject, readObject, reader);
                var target = new Selection(selected.ExpandWhole, false, fields, NoFragments);
                return new FieldSelection(target, target, []);
            }
            case FieldKind.Component or FieldKind.Components when selected.ExpandWhole || inner is not null:
            {
                var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
                foreach (var key in codeField.Components)
                {
                    if (Code.FindType(key) is { IsComponent: true } codeComponent && ReadType(codeComponent) is { } readComponent)
                    {
                        var fields = inner is null ? NoFields : ConvertFields(inner, codeComponent, readComponent, reader);
                        fragments[readComponent.Key] = new Selection(selected.ExpandWhole, false, fields, NoFragments);
                    }
                }
                if (fragments.Count > 0)
                {
                    var target = new Selection(false, false, NoFields, fragments);
                    return new FieldSelection(target, target, []);
                }
                break;
            }
        }
        return new FieldSelection(null, null, []);
    }

    private Selection TargetSelection(FieldSchema codeField, SelectionPlan? inner, bool whole, Reader reader)
    {
        var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
        foreach (var key in codeField.Targets)
        {
            if (Code.FindType(key) is { } codeTarget && ReadType(codeTarget) is { } readTarget)
            {
                var fields = inner is null ? NoFields : ConvertFields(inner, codeTarget, readTarget, reader);
                fragments[readTarget.Key] = new Selection(whole, false, fields, NoFragments);
            }
        }
        return fragments.Count == 0
            ? Selection.All
            : new Selection(false, false, NoFields, fragments);
    }

    private static FieldSchema? FindCodeField(IFieldSet set, string key) => set.FindField(key) ?? (set as ContentTypeSchema)?.Computed.FirstOrDefault(c => c.Key == key);

    private static bool IsComputed(IFieldSet set, string key) => set is ContentTypeSchema type && type.FindField(key) is null && type.Computed.Any(c => c.Key == key);

    private static IFieldSet? FindSet(SelectionPlan plan, IReadOnlyList<IFieldSet> sets, string key) =>
        sets.FirstOrDefault(s => FindCodeField(s, key) is not null);

    /// <summary>Reads an expression tree for the fields it touches and refuses what it can't know.</summary>
    private sealed class Analyser(ReadModel model, IReadOnlyList<ContentTypeSchema> types, ParameterExpression root)
    {
        private readonly Dictionary<ParameterExpression, Info> _bindings = [];
        private readonly string _rootName = root.Name ?? "d";
        private readonly SelectionPlan _rootPlan = new();

        public SelectionPlan Analyse(LambdaExpression selector)
        {
            var body = Visit(selector.Body);
            if (selector.Body == root || body is ModelInfo modelInfo && ReferenceEquals(modelInfo.Frame, _rootPlan))
            {
                throw Refuse($"The selector returns '{_rootName}' itself, so it doesn't say what it reads.", root, _rootName);
            }
            MarkWhole(body);
            return _rootPlan;
        }

        private abstract record Info(string Path);

        private sealed record ModelInfo(string Path, IReadOnlyList<IFieldSet> Sets, SelectionPlan Frame, ProjectionField? Origin = null) : Info(Path);

        private sealed record FieldInfo(string Path) : Info(Path);

        private sealed record RefInfo(string Path, FieldSchema Field, ProjectionField Plan) : Info(Path);

        private sealed record ComponentInfo(string Path, FieldSchema Field, ProjectionField Plan, IReadOnlyList<ContentTypeSchema> Components) : Info(Path);

        private sealed record CollectionInfo(string Path, Info Element) : Info(Path);

        private sealed record ContainerInfo(string Path, IReadOnlyDictionary<string, Info> Members) : Info(Path);

        private bool IsRoot(Info info) => info is ModelInfo model && ReferenceEquals(model.Frame, _rootPlan);

        private static bool IsModelBearing(Info info) => info switch
        {
            ModelInfo or RefInfo or ComponentInfo => true,
            CollectionInfo collection => IsModelBearing(collection.Element),
            ContainerInfo container => container.Members.Values.Any(IsModelBearing),
            _ => false,
        };

        /// <summary>The selector returns or embeds a model value whole: all fields of its model are needed.</summary>
        private void MarkWhole(Info info)
        {
            if (IsRoot(info))
            {
                return;
            }
            switch (info)
            {
                case ModelInfo model:
                    if (model.Origin is { } origin)
                    {
                        origin.ExpandWhole = true;
                    }
                    break;
                case ComponentInfo component:
                    component.Plan.ExpandWhole = true;
                    break;
                case CollectionInfo collection:
                    MarkWhole(collection.Element);
                    break;
                case ContainerInfo container:
                    foreach (var member in container.Members.Values)
                    {
                        MarkWhole(member);
                    }
                    break;
            }
        }

        private Info Visit(Expression node) => node switch
        {
            ParameterExpression p => Parameter(p),
            ConstantExpression => new FieldInfo(_rootName),
            MemberExpression m => Member(m),
            MethodCallExpression call => Call(call),
            UnaryExpression u => Unary(u),
            BinaryExpression b => Binary(b),
            ConditionalExpression c => Conditional(c),
            NewExpression n => New(n),
            MemberInitExpression init => MemberInit(init),
            ListInitExpression init => ListInit(init),
            IndexExpression index => Index(index),
            NewArrayExpression array => NewArray(array),
            TypeBinaryExpression check => Visit(check.Expression) is { } checkedInfo ? new FieldInfo(checkedInfo.Path) : new FieldInfo(_rootName),
            DefaultExpression => new FieldInfo(_rootName),
            InvocationExpression invoke => Invocation(invoke),
            SwitchExpression s => Switch(s),
            LambdaExpression => throw Refuse("The selector contains a nested lambda the selector can't read.", node, _rootName),
            _ => throw Refuse($"The selector uses {node.NodeType}, which can't say what it reads.", node, _rootName),
        };

        private Info Parameter(ParameterExpression p)
        {
            if (_bindings.TryGetValue(p, out var bound))
            {
                return bound;
            }
            if (p == root)
            {
                return new ModelInfo(_rootName, [.. types], _rootPlan);
            }
            return new FieldInfo(p.Name ?? _rootName);
        }

        private Info Member(MemberExpression m)
        {
            var member = m.Member;
            if (m.Expression is null)
            {
                return new FieldInfo(_rootName);
            }
            var receiver = Visit(m.Expression);
            var path = $"{receiver.Path}.{member.Name}";
            switch (receiver)
            {
                case ModelInfo modelInfo:
                    return ModelMember(modelInfo, member, path);
                case RefInfo reference when member.Name == "Entry":
                    reference.Plan.ExpandReference = true;
                    var targets = reference.Field.Targets.Select(model.Code.FindType).OfType<ContentTypeSchema>()
                        .Where(t => m.Type.IsAssignableFrom(model.ClrTypeOf(t))).Cast<IFieldSet>().ToList();
                    if (targets.Count == 0)
                    {
                        targets = [.. reference.Field.Targets.Select(model.Code.FindType).OfType<ContentTypeSchema>()];
                    }
                    return new ModelInfo(path, targets, reference.Plan.Children(), reference.Plan);
                case ComponentInfo component when member.Name == "Value":
                    var components = component.Components.Where(t => m.Type.IsAssignableFrom(model.ClrTypeOf(t))).Cast<IFieldSet>().ToList();
                    if (components.Count == 0)
                    {
                        components = [.. component.Components];
                    }
                    return new ModelInfo(path, components, component.Plan.Children(), component.Plan);
                case ContainerInfo container when container.Members.TryGetValue(member.Name, out var memberInfo):
                    return memberInfo;
                case CollectionInfo:
                case RefInfo:
                case ComponentInfo:
                case ContainerInfo:
                case FieldInfo:
                    return new FieldInfo(path);
                default:
                    throw Refuse($"The selector reads '{path}', which isn't a field it can read.", m, path);
            }
        }

        private Info ModelMember(ModelInfo receiver, MemberInfo member, string path)
        {
            var sets = receiver.Sets;
            var key = ReadModel.FieldKey(member.Name);
            if (FindSet(receiver.Frame, sets, key) is null)
            {
                var named = sets.SelectMany(s => s.Fields.Concat((s as ContentTypeSchema)?.Computed ?? []))
                    .FirstOrDefault(f => ReadModel.PropertyName(f.Key) == member.Name);
                if (named is null)
                {
                    throw Refuse($"The selector reads '{path}', which isn't a field of {Describe(sets)}.", member, path);
                }
                key = named.Key;
            }
            var field = sets.Select(s => FindCodeField(s, key)).FirstOrDefault(f => f is not null)
                ?? throw Refuse($"The selector reads '{path}', which has no field '{key}'.", member, path);
            var selected = receiver.Frame.Field(key);
            if (sets.Any(s => IsComputed(s, key)))
            {
                receiver.Frame.Computed = true;
            }
            if (IsComputed(sets[0], key) && field.Kind is not (FieldKind.Ref or FieldKind.Refs or FieldKind.Object or FieldKind.Objects
                or FieldKind.Component or FieldKind.Components))
            {
                return new FieldInfo(path);
            }
            return field.Kind switch
            {
                FieldKind.Ref => new RefInfo(path, field, selected),
                FieldKind.Refs => new CollectionInfo(path, new RefInfo(path + "[]", field, selected)),
                FieldKind.Component => new ComponentInfo(path, field, selected, Components(field)),
                FieldKind.Components => new CollectionInfo(path, new ComponentInfo(path + "[]", field, selected, Components(field))),
                FieldKind.Object when field.Object is { } objectType => new ModelInfo(path, [objectType], selected.Children(), selected),
                FieldKind.Objects when field.Object is { } objectType => new CollectionInfo(path, new ModelInfo(path + "[]", [objectType], selected.Children(), selected)),
                _ => new FieldInfo(path),
            };
        }

        private IReadOnlyList<ContentTypeSchema> Components(FieldSchema field) =>
            [.. field.Components.Select(model.Code.FindType).OfType<ContentTypeSchema>()];

        private static readonly HashSet<string> ElementPreserving = new(StringComparer.Ordinal)
        {
            "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Order", "OrderDescending",
            "Skip", "SkipWhile", "SkipLast", "Take", "TakeWhile", "TakeLast", "Distinct", "DistinctBy", "Reverse",
            "AsEnumerable", "AsQueryable", "ToList", "ToArray", "ToHashSet", "DefaultIfEmpty", "Append", "Prepend",
        };

        private static readonly HashSet<string> ElementReturning = new(StringComparer.Ordinal)
        {
            "First", "FirstOrDefault", "Last", "LastOrDefault", "Single", "SingleOrDefault", "ElementAt", "ElementAtOrDefault",
            "MaxBy", "MinBy",
        };

        private static readonly HashSet<string> ScalarReturning = new(StringComparer.Ordinal)
        {
            "Any", "All", "Count", "LongCount", "Sum", "Min", "Max", "Average", "Contains", "SequenceEqual",
        };

        private static readonly HashSet<string> SequenceCombining = new(StringComparer.Ordinal)
        {
            "Concat", "Union", "UnionBy", "Intersect", "IntersectBy", "Except", "ExceptBy", "Join", "GroupJoin", "Zip",
        };

        private Info Call(MethodCallExpression call)
        {
            var name = call.Method.Name;
            var extension = call.Object is null && call.Method.IsStatic && IsCollectionMethod(call.Method) && call.Arguments.Count > 0;
            Info? receiver = null;
            if (call.Object is not null)
            {
                receiver = Visit(call.Object);
                if (receiver is ModelInfo model)
                {
                    throw Refuse($"The selector calls method '{name}' on '{model.Path}', so it doesn't say what it reads.", call, model.Path);
                }
                if (name == "get_Item" && receiver is CollectionInfo indexedReceiver)
                {
                    foreach (var argument in call.Arguments)
                    {
                        var index = Visit(argument);
                        if (IsRoot(index) || IsModelBearing(index))
                        {
                            throw Refuse($"The selector passes '{index.Path}' to an index, so it doesn't say what it reads.", argument, index.Path);
                        }
                    }
                    return indexedReceiver.Element;
                }
                if (IsModelBearing(receiver))
                {
                    throw Refuse($"The selector calls method '{name}' on '{receiver.Path}', so it doesn't say what it reads.", call, receiver.Path);
                }
            }
            else if (extension)
            {
                receiver = Visit(call.Arguments[0]);
                if (receiver is ModelInfo model)
                {
                    throw Refuse($"The selector passes '{model.Path}' to '{name}', so it doesn't say what it reads.", call, model.Path);
                }
            }
            var source = receiver as CollectionInfo
                ?? (extension && receiver is FieldInfo fieldReceiver ? new CollectionInfo(fieldReceiver.Path, fieldReceiver) : null);
            var parameters = call.Method.GetParameters();
            var start = extension ? 1 : 0;
            if (name == "get_Item" && call.Object is not null && receiver is CollectionInfo indexed)
            {
                return indexed.Element;
            }
            if (source is not null && CollectionCall(call, name, source, parameters, start) is { } result)
            {
                return result;
            }
            if (source is not null && IsModelBearing(source.Element))
            {
                throw Refuse($"The selector calls '{name}' on '{source.Path}', which isn't supported for a model collection.", call, source.Path);
            }
            for (var i = start; i < call.Arguments.Count; i++)
            {
                var argument = VisitArgument(call, call.Arguments[i], i < parameters.Length ? parameters[i] : null, i == start ? source?.Element : null);
                if (IsModelBearing(argument))
                {
                    throw Refuse($"The selector passes '{argument.Path}' to '{name}', so it doesn't say what it reads.", call, argument.Path);
                }
            }
            return new FieldInfo($"{receiver?.Path ?? _rootName}.{name}()");
        }

        private Info? CollectionCall(MethodCallExpression call, string name, CollectionInfo source, ParameterInfo[] parameters, int start)
        {
            if (name == "Select")
            {
                var body = VisitArgument(call, call.Arguments[start], parameters[start], source.Element, new FieldInfo("index"));
                return new CollectionInfo($"{source.Path}.Select", body);
            }
            if (name == "SelectMany")
            {
                var selector = VisitArgument(call, call.Arguments[start], parameters[start], source.Element, new FieldInfo("index"));
                var inner = selector is CollectionInfo nested ? nested.Element : selector;
                if (call.Arguments.Count > start + 1)
                {
                    var result = VisitArgument(call, call.Arguments[start + 1], parameters[start + 1], source.Element, inner);
                    return new CollectionInfo($"{source.Path}.SelectMany", result);
                }
                return new CollectionInfo($"{source.Path}.SelectMany", inner);
            }
            if (name is "Cast" or "OfType")
            {
                var narrowed = call.Method.IsGenericMethod ? Narrow(source.Element, call.Method.GetGenericArguments()[0]) : source.Element;
                return new CollectionInfo($"{source.Path}.{name}", narrowed);
            }
            if (ElementPreserving.Contains(name))
            {
                VisitCollectionArguments(call, start, parameters, source.Element, new FieldInfo("index"));
                return new CollectionInfo($"{source.Path}.{name}", source.Element);
            }
            if (ElementReturning.Contains(name))
            {
                VisitCollectionArguments(call, start, parameters, source.Element);
                return source.Element;
            }
            if (ScalarReturning.Contains(name))
            {
                VisitCollectionArguments(call, start, parameters, source.Element);
                return new FieldInfo($"{source.Path}.{name}()");
            }
            if (name is "GroupBy" or "ToDictionary" or "ToLookup" or "Aggregate")
            {
                if (IsModelBearing(source.Element))
                {
                    throw Refuse($"The selector uses '{name}' on '{source.Path}', which isn't supported for a model collection.", call, source.Path);
                }
                VisitCollectionArguments(call, start, parameters, source.Element);
                return new FieldInfo($"{source.Path}.{name}()");
            }
            if (SequenceCombining.Contains(name))
            {
                if (IsModelBearing(source.Element))
                {
                    throw Refuse($"The selector uses '{name}' on '{source.Path}', which isn't supported for a model collection.", call, source.Path);
                }
                VisitCollectionArguments(call, start, parameters, source.Element);
                return new FieldInfo($"{source.Path}.{name}()");
            }
            if (name is "Chunk" && IsModelBearing(source.Element))
            {
                throw Refuse($"The selector uses '{name}' on '{source.Path}', which isn't supported for a model collection.", call, source.Path);
            }
            return null;
        }

        private void VisitCollectionArguments(MethodCallExpression call, int start, ParameterInfo[] parameters, Info element, Info? second = null)
        {
            for (var i = start; i < call.Arguments.Count; i++)
            {
                VisitArgument(call, call.Arguments[i], i < parameters.Length ? parameters[i] : null,
                    i == start ? element : null, i == start ? second : null);
            }
        }

        private Info VisitArgument(MethodCallExpression call, Expression argument, ParameterInfo? parameter, Info? first = null, Info? second = null)
        {
            if (argument is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression quoted })
            {
                argument = quoted;
            }
            if (argument is LambdaExpression lambda)
            {
                return Lambda(lambda, first, second);
            }
            var value = Visit(argument);
            if (IsRoot(value))
            {
                throw Refuse($"The selector passes '{value.Path}' itself to '{call.Method.Name}', so it doesn't say what it reads.", argument, value.Path);
            }
            if (IsModelBearing(value))
            {
                throw Refuse($"The selector passes '{value.Path}' to '{call.Method.Name}', so it doesn't say what it reads.", argument, value.Path);
            }
            if (first is not null && IsModelBearing(first) && parameter is not null && IsDelegateType(parameter.ParameterType))
            {
                throw Refuse($"The selector passes a captured delegate to '{call.Method.Name}', so it can't say what it reads.", argument, first.Path);
            }
            return value;
        }

        private Info Lambda(LambdaExpression lambda, Info? first, Info? second)
        {
            for (var i = 0; i < lambda.Parameters.Count; i++)
            {
                _bindings[lambda.Parameters[i]] = i == 0 && first is not null ? first
                    : i == 1 && second is not null ? second
                    : new FieldInfo(lambda.Parameters[i].Name ?? _rootName);
            }
            try
            {
                var body = Visit(lambda.Body);
                if (IsRoot(body))
                {
                    throw Refuse($"The selector returns '{_rootName}' itself from a lambda, so it doesn't say what it reads.", lambda.Body, _rootName);
                }
                return body;
            }
            finally
            {
                foreach (var parameter in lambda.Parameters)
                {
                    _bindings.Remove(parameter);
                }
            }
        }

        private Info Narrow(Info info, Type type)
        {
            if (info is ModelInfo infoModel)
            {
                var narrowed = infoModel.Sets.Where(s => type.IsAssignableFrom(model.ClrTypeOf(s))).Cast<IFieldSet>().ToList();
                return narrowed.Count == 0 ? infoModel : infoModel with { Sets = narrowed };
            }
            return info;
        }

        private static bool IsDelegateType(Type type) =>
            typeof(Delegate).IsAssignableFrom(type)
            || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Expression<>));

        private static bool IsCollectionMethod(MethodInfo method)
        {
            if (!method.IsStatic)
            {
                return false;
            }
            if (method.DeclaringType == typeof(Enumerable) || method.DeclaringType == typeof(Queryable))
            {
                return true;
            }
            if (!method.IsDefined(typeof(ExtensionAttribute), false))
            {
                return false;
            }
            return method.GetParameters().FirstOrDefault() is { } first
                && first.ParameterType != typeof(string)
                && typeof(System.Collections.IEnumerable).IsAssignableFrom(first.ParameterType);
        }

        private Info Unary(UnaryExpression node)
        {
            var operand = Visit(node.Operand);
            if (node.NodeType == ExpressionType.ArrayLength)
            {
                return new FieldInfo(operand.Path);
            }
            if (node.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs && operand is ModelInfo converted)
            {
                var narrowed = converted.Sets.Where(s => node.Type.IsAssignableFrom(model.ClrTypeOf(s))).Cast<IFieldSet>().ToList();
                return narrowed.Count == 0 ? converted : converted with { Sets = narrowed };
            }
            // A wrapper conversion keeps what the value bears: a container or reference cast to object is still one.
            return operand;
        }

        private Info Binary(BinaryExpression node)
        {
            var left = Visit(node.Left);
            var right = Visit(node.Right);
            if (node.Conversion is not null)
            {
                Visit(node.Conversion.Body);
            }
            if (node.NodeType == ExpressionType.Coalesce && (IsModelBearing(left) || IsModelBearing(right)))
            {
                throw Refuse($"The selector coalesces '{left.Path}' and '{right.Path}', so it doesn't say what it reads.", node,
                    IsModelBearing(left) ? left.Path : right.Path);
            }
            if (left is ModelInfo l && right is ModelInfo r)
            {
                if (ReferenceEquals(l.Frame, r.Frame))
                {
                    return new FieldInfo(l.Path);
                }
                throw Refuse($"The selector compares '{l.Path}' and '{r.Path}', so it doesn't say what it reads.", node, l.Path);
            }
            if (left is ModelInfo ml)
            {
                if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && IsNull(node.Right))
                {
                    return new FieldInfo(ml.Path);
                }
                throw Refuse($"The selector passes '{ml.Path}' on, so it doesn't say what it reads.", node, ml.Path);
            }
            if (right is ModelInfo mr)
            {
                if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && IsNull(node.Left))
                {
                    return new FieldInfo(mr.Path);
                }
                throw Refuse($"The selector passes '{mr.Path}' on, so it doesn't say what it reads.", node, mr.Path);
            }
            return new FieldInfo(_rootName);
        }

        private static bool IsNull(Expression e) => e is ConstantExpression { Value: null } or DefaultExpression;

        private Info Conditional(ConditionalExpression node)
        {
            Visit(node.Test);
            var whenTrue = Visit(node.IfTrue);
            var whenFalse = Visit(node.IfFalse);
            if (whenTrue is ModelInfo t && whenFalse is ModelInfo f)
            {
                if (ReferenceEquals(t.Frame, f.Frame))
                {
                    return t;
                }
                throw Refuse($"The selector chooses between '{t.Path}' and '{f.Path}', so it doesn't say what it reads.", node, t.Path);
            }
            if (whenTrue is ModelInfo m && IsNull(node.IfFalse))
            {
                return m;
            }
            if (whenFalse is ModelInfo n && IsNull(node.IfTrue))
            {
                return n;
            }
            if (whenTrue is ModelInfo || whenFalse is ModelInfo)
            {
                var value = whenTrue as ModelInfo ?? whenFalse as ModelInfo;
                throw Refuse($"The selector passes '{value!.Path}' on conditionally, so it doesn't say what it reads.", node, value.Path);
            }
            if (IsModelBearing(whenTrue) || IsModelBearing(whenFalse))
            {
                if (IsModelBearing(whenTrue) && IsNull(node.IfFalse))
                {
                    return whenTrue;
                }
                if (IsModelBearing(whenFalse) && IsNull(node.IfTrue))
                {
                    return whenFalse;
                }
                if (IsModelBearing(whenTrue) && IsModelBearing(whenFalse) && SameSource(whenTrue, whenFalse))
                {
                    return whenTrue;
                }
                var path = IsModelBearing(whenTrue) ? whenTrue.Path : whenFalse.Path;
                throw Refuse($"The selector chooses between '{whenTrue.Path}' and '{whenFalse.Path}', so it doesn't say what it reads.", node, path);
            }
            return new FieldInfo(_rootName);
        }

        private static bool IsContainer(Type type) =>
            type.Name.Contains("AnonymousType", StringComparison.Ordinal)
            || type.Name.StartsWith("<>", StringComparison.Ordinal)
            || (type.IsGenericType && type.GetGenericTypeDefinition().FullName?.StartsWith("System.ValueTuple", StringComparison.Ordinal) == true)
            || (type.IsGenericType && type.GetGenericTypeDefinition().FullName?.StartsWith("System.Tuple", StringComparison.Ordinal) == true);

        private Info New(NewExpression node)
        {
            if (IsContainer(node.Type))
            {
                var members = new Dictionary<string, Info>(StringComparer.Ordinal);
                for (var i = 0; i < node.Arguments.Count; i++)
                {
                    var info = Visit(node.Arguments[i]);
                    if (IsRoot(info))
                    {
                        throw Refuse($"The selector passes '{info.Path}' itself on, so it doesn't say what it reads.", node, info.Path);
                    }
                    var memberName = i < node.Members?.Count ? node.Members![i].Name : $"Item{i + 1}";
                    members[memberName] = info;
                }
                return new ContainerInfo(_rootName, members);
            }
            foreach (var argument in node.Arguments)
            {
                var info = Visit(argument);
                if (IsRoot(info))
                {
                    throw Refuse($"The selector passes '{info.Path}' itself on, so it doesn't say what it reads.", node, info.Path);
                }
                if (IsModelBearing(info))
                {
                    throw Refuse($"The selector passes '{info.Path}' to a constructor, so it doesn't say what it reads.", node, info.Path);
                }
            }
            return new FieldInfo(_rootName);
        }

        private Info NewArray(NewArrayExpression node)
        {
            var elements = new List<Info>();
            foreach (var expression in node.Expressions)
            {
                var info = Visit(expression);
                if (IsRoot(info))
                {
                    throw Refuse($"The selector passes '{info.Path}' itself on, so it doesn't say what it reads.", node, info.Path);
                }
                elements.Add(info);
            }
            return MakeCollection(_rootName, elements, node);
        }

        private Info MakeCollection(string path, IReadOnlyList<Info> elements, object node)
        {
            if (elements.Count == 0)
            {
                return new CollectionInfo(path, new FieldInfo(path));
            }
            // A collection with any model-bearing element stays model-bearing even when a scalar came first.
            var model = elements.Where(IsModelBearing).ToList();
            if (model.Count > 0)
            {
                var element = model[0];
                for (var i = 1; i < model.Count; i++)
                {
                    if (!SameSource(element, model[i]))
                    {
                        throw Refuse($"The selector combines '{element.Path}' with '{model[i].Path}' in a collection, so it doesn't say what it reads.", node, element.Path);
                    }
                }
                return new CollectionInfo(path, element);
            }
            return new CollectionInfo(path, elements[0]);
        }

        private static bool SameSource(Info a, Info b) => (a, b) switch
        {
            (ModelInfo x, ModelInfo y) => ReferenceEquals(x.Frame, y.Frame),
            (RefInfo x, RefInfo y) => ReferenceEquals(x.Plan, y.Plan) && ReferenceEquals(x.Field, y.Field),
            (ComponentInfo x, ComponentInfo y) => ReferenceEquals(x.Plan, y.Plan) && ReferenceEquals(x.Field, y.Field),
            (CollectionInfo x, CollectionInfo y) => SameSource(x.Element, y.Element),
            (ContainerInfo x, ContainerInfo y) => x.Members.Count == y.Members.Count
                && x.Members.All(p => y.Members.TryGetValue(p.Key, out var other) && SameSource(p.Value, other)),
            _ => a is FieldInfo && b is FieldInfo,
        };

        private Info MemberInit(MemberInitExpression node)
        {
            Visit(node.NewExpression);
            var members = new Dictionary<string, Info>(StringComparer.Ordinal);
            foreach (var binding in node.Bindings)
            {
                members[binding.Member.Name] = BindingInfo(binding);
            }
            return members.Count == 0 ? new FieldInfo(_rootName) : new ContainerInfo(_rootName, members);
        }

        private Info BindingInfo(MemberBinding binding)
        {
            switch (binding)
            {
                case MemberAssignment assignment:
                {
                    var info = Visit(assignment.Expression);
                    if (IsRoot(info))
                    {
                        throw Refuse($"The selector passes '{info.Path}' itself on, so it doesn't say what it reads.", assignment, info.Path);
                    }
                    return info;
                }
                case MemberMemberBinding nested:
                {
                    var members = new Dictionary<string, Info>(StringComparer.Ordinal);
                    foreach (var inner in nested.Bindings)
                    {
                        members[inner.Member.Name] = BindingInfo(inner);
                    }
                    return members.Count == 0 ? new FieldInfo(_rootName) : new ContainerInfo(_rootName, members);
                }
                case MemberListBinding list:
                {
                    var elements = new List<Info>();
                    foreach (var initializer in list.Initializers)
                    {
                        foreach (var argument in initializer.Arguments)
                        {
                            var info = Visit(argument);
                            if (IsRoot(info))
                            {
                                throw Refuse($"The selector passes '{info.Path}' itself on, so it doesn't say what it reads.", initializer, info.Path);
                            }
                            elements.Add(info);
                        }
                    }
                    return MakeCollection(_rootName, elements, list);
                }
                default:
                    throw Refuse($"The selector uses a {binding.BindingType} initializer the selector can't read.", binding, _rootName);
            }
        }

        private Info ListInit(ListInitExpression node)
        {
            Visit(node.NewExpression);
            var elements = new List<Info>();
            foreach (var init in node.Initializers)
            {
                foreach (var argument in init.Arguments)
                {
                    var info = Visit(argument);
                    if (IsRoot(info))
                    {
                        throw Refuse($"The selector passes '{info.Path}' itself on, so it doesn't say what it reads.", init, info.Path);
                    }
                    elements.Add(info);
                }
            }
            return MakeCollection(_rootName, elements, node);
        }

        private Info Index(IndexExpression node)
        {
            var receiver = Visit(node.Object!);
            if (IsRoot(receiver))
            {
                throw Refuse($"The selector passes '{receiver.Path}' itself on, so it doesn't say what it reads.", node, receiver.Path);
            }
            foreach (var argument in node.Arguments)
            {
                var info = Visit(argument);
                if (IsRoot(info))
                {
                    throw Refuse($"The selector passes '{info.Path}' itself on, so it doesn't say what it reads.", argument, info.Path);
                }
                if (IsModelBearing(info))
                {
                    throw Refuse($"The selector passes '{info.Path}' to an index, so it doesn't say what it reads.", argument, info.Path);
                }
            }
            return receiver is CollectionInfo collection ? collection.Element : new FieldInfo($"{receiver.Path}[…]");
        }

        private Info Invocation(InvocationExpression node)
        {
            var target = Visit(node.Expression);
            if (IsRoot(target))
            {
                throw Refuse($"The selector passes '{target.Path}' itself on, so it doesn't say what it reads.", node, target.Path);
            }
            foreach (var argument in node.Arguments)
            {
                var info = Visit(argument);
                if (IsRoot(info))
                {
                    throw Refuse($"The selector passes '{info.Path}' itself to a function, so it doesn't say what it reads.", argument, info.Path);
                }
                if (IsModelBearing(info))
                {
                    throw Refuse($"The selector passes '{info.Path}' to a function, so it doesn't say what it reads.", argument, info.Path);
                }
            }
            return new FieldInfo(_rootName);
        }

        private Info Switch(SwitchExpression node)
        {
            var value = Visit(node.SwitchValue);
            if (IsRoot(value))
            {
                throw Refuse($"The selector passes '{value.Path}' itself on, so it doesn't say what it reads.", node.SwitchValue, value.Path);
            }
            if (IsModelBearing(value))
            {
                throw Refuse($"The selector switches on '{value.Path}', so it doesn't say what it reads.", node.SwitchValue, value.Path);
            }
            foreach (var arm in node.Cases)
            {
                foreach (var test in arm.TestValues)
                {
                    var tested = Visit(test);
                    if (IsRoot(tested))
                    {
                        throw Refuse($"The selector passes '{tested.Path}' itself on, so it doesn't say what it reads.", test, tested.Path);
                    }
                }
                var info = Visit(arm.Body);
                if (IsRoot(info))
                {
                    throw Refuse($"The selector returns '{_rootName}' itself from a switch, so it doesn't say what it reads.", arm.Body, info.Path);
                }
                if (IsModelBearing(info))
                {
                    throw Refuse($"The selector chooses '{info.Path}' in a switch, so it doesn't say what it reads.", arm.Body, info.Path);
                }
            }
            if (node.DefaultBody is not null)
            {
                var info = Visit(node.DefaultBody);
                if (IsRoot(info))
                {
                    throw Refuse($"The selector returns '{_rootName}' itself from a switch, so it doesn't say what it reads.", node.DefaultBody, info.Path);
                }
                if (IsModelBearing(info))
                {
                    throw Refuse($"The selector chooses '{info.Path}' in a switch, so it doesn't say what it reads.", node.DefaultBody, info.Path);
                }
            }
            return new FieldInfo(_rootName);
        }

        private static string Describe(IReadOnlyList<IFieldSet> sets) =>
            string.Join(" or ", sets.Select(s => s switch
            {
                ContentTypeSchema type => type.Manifest.Name,
                ObjectSchema obj => obj.Name,
                _ => "the type",
            }).Distinct(StringComparer.Ordinal));

        private static ArgumentException Refuse(string message, object? offending, string path) =>
            new($"{message} (at '{path}', {offending ?? "selector"}).", "selector");
    }

    /// <summary>The structural shape of a selector expression: types, members, methods, parameter types and literal values, not captured closures.</summary>
    private static class ExpressionShape
    {
        public static string Key(LambdaExpression selector)
        {
            var parameters = new Dictionary<ParameterExpression, int>();
            var text = new StringBuilder();
            Build(selector.Body, text, parameters);
            return text.ToString();
        }

        public static bool HasCapture(LambdaExpression selector)
        {
            var finder = new CaptureFinder();
            finder.Visit(selector.Body);
            return finder.Found;
        }

        /// <summary>A length-prefixed token: no literal or name can imitate another's delimiters.</summary>
        private static void Token(StringBuilder sb, string? value)
        {
            if (value is null)
            {
                sb.Append('~');
                return;
            }
            sb.Append(value.Length).Append(':').Append(value);
        }

        private static void TypeToken(StringBuilder sb, Type? type) => Token(sb, type?.AssemblyQualifiedName ?? type?.FullName);

        private static void MethodToken(StringBuilder sb, MethodInfo? method)
        {
            if (method is null)
            {
                sb.Append('~');
                return;
            }
            TypeToken(sb, method.DeclaringType);
            sb.Append('.');
            Token(sb, method.Name);
            sb.Append(method.IsStatic ? "|static|" : "|instance|");
            TypeToken(sb, method.ReturnType);
            sb.Append('(');
            foreach (var parameter in method.GetParameters())
            {
                TypeToken(sb, parameter.ParameterType);
                sb.Append(parameter.IsOut ? ":out," : ",");
            }
            sb.Append(")|");
            foreach (var argument in method.GetGenericArguments())
            {
                TypeToken(sb, argument);
                sb.Append(',');
            }
        }

        private static void Build(Expression e, StringBuilder sb, Dictionary<ParameterExpression, int> parameters)
        {
            switch (e)
            {
                case LambdaExpression lambda:
                    foreach (var parameter in lambda.Parameters)
                    {
                        if (!parameters.ContainsKey(parameter))
                        {
                            parameters[parameter] = parameters.Count;
                        }
                    }
                    sb.Append("L(");
                    TypeToken(sb, lambda.ReturnType);
                    sb.Append('|');
                    sb.Append(lambda.Parameters.Count).Append('|');
                    foreach (var parameter in lambda.Parameters)
                    {
                        TypeToken(sb, parameter.Type);
                        sb.Append(',');
                    }
                    sb.Append('|');
                    Build(lambda.Body, sb, parameters);
                    sb.Append(')');
                    break;
                case ParameterExpression p:
                    if (!parameters.TryGetValue(p, out var id))
                    {
                        id = parameters.Count;
                        parameters[p] = id;
                    }
                    sb.Append("P(").Append(id).Append(':');
                    TypeToken(sb, p.Type);
                    sb.Append(')');
                    break;
                case ConstantExpression c:
                    sb.Append("C(");
                    TypeToken(sb, c.Type);
                    sb.Append(':');
                    if (IsCaptureConstant(c))
                    {
                        sb.Append("capture");
                    }
                    else
                    {
                        Literal(sb, c.Value);
                    }
                    sb.Append(')');
                    break;
                case MemberExpression m:
                    sb.Append("M(");
                    if (m.Expression is null)
                    {
                        sb.Append("static");
                    }
                    else
                    {
                        Build(m.Expression, sb, parameters);
                    }
                    sb.Append('|').Append(m.Member.MemberType).Append('|');
                    TypeToken(sb, m.Member.DeclaringType);
                    sb.Append('|');
                    Token(sb, m.Member.Name);
                    sb.Append(')');
                    break;
                case MethodCallExpression call:
                    sb.Append("Call(");
                    TypeToken(sb, call.Method.DeclaringType);
                    sb.Append('|');
                    Token(sb, call.Method.Name);
                    sb.Append('|').Append(call.Method.IsStatic ? "static" : "instance").Append('|');
                    Token(sb, call.Method.ToString());
                    sb.Append('|').Append(call.Method.GetGenericArguments().Length).Append('|');
                    foreach (var argument in call.Method.GetGenericArguments())
                    {
                        TypeToken(sb, argument);
                        sb.Append(',');
                    }
                    sb.Append('|').Append(call.Method.GetParameters().Length).Append('|');
                    foreach (var parameter in call.Method.GetParameters())
                    {
                        TypeToken(sb, parameter.ParameterType);
                        sb.Append(parameter.IsOut ? ":out," : ",");
                    }
                    sb.Append('|');
                    if (call.Object is not null)
                    {
                        Build(call.Object, sb, parameters);
                    }
                    else
                    {
                        sb.Append("static");
                    }
                    sb.Append('|').Append(call.Arguments.Count).Append('|');
                    foreach (var argument in call.Arguments)
                    {
                        Build(argument, sb, parameters);
                        sb.Append(';');
                    }
                    sb.Append(')');
                    break;
                case UnaryExpression u:
                    sb.Append("U(").Append(u.NodeType).Append(':');
                    TypeToken(sb, u.Type);
                    sb.Append(':');
                    Build(u.Operand, sb, parameters);
                    sb.Append(')');
                    break;
                case BinaryExpression b:
                    sb.Append("B(").Append(b.NodeType).Append(':');
                    TypeToken(sb, b.Type);
                    sb.Append(':').Append(b.IsLifted).Append(':').Append(b.IsLiftedToNull).Append(':');
                    MethodToken(sb, b.Method);
                    sb.Append(':');
                    Build(b.Left, sb, parameters);
                    sb.Append(';');
                    Build(b.Right, sb, parameters);
                    if (b.Conversion is not null)
                    {
                        sb.Append(";conv:");
                        Build(b.Conversion, sb, parameters);
                    }
                    sb.Append(')');
                    break;
                case ConditionalExpression c:
                    sb.Append("?(");
                    Build(c.Test, sb, parameters);
                    sb.Append(';');
                    Build(c.IfTrue, sb, parameters);
                    sb.Append(';');
                    Build(c.IfFalse, sb, parameters);
                    sb.Append(')');
                    break;
                case NewExpression n:
                    sb.Append("N(");
                    TypeToken(sb, n.Type);
                    sb.Append(':');
                    if (n.Constructor is not null)
                    {
                        TypeToken(sb, n.Constructor.DeclaringType);
                        sb.Append('(').Append(n.Constructor.GetParameters().Length).Append(':');
                        foreach (var parameter in n.Constructor.GetParameters())
                        {
                            TypeToken(sb, parameter.ParameterType);
                            sb.Append(',');
                        }
                        sb.Append("):");
                    }
                    sb.Append(n.Arguments.Count).Append('|');
                    foreach (var argument in n.Arguments)
                    {
                        Build(argument, sb, parameters);
                        sb.Append(';');
                    }
                    sb.Append(')');
                    break;
                case NewArrayExpression a:
                    sb.Append("A(").Append(a.NodeType).Append(':');
                    TypeToken(sb, a.Type);
                    sb.Append(':').Append(a.Expressions.Count).Append('|');
                    foreach (var expression in a.Expressions)
                    {
                        Build(expression, sb, parameters);
                        sb.Append(';');
                    }
                    sb.Append(')');
                    break;
                case MemberInitExpression init:
                    sb.Append("MI(");
                    Build(init.NewExpression, sb, parameters);
                    sb.Append('|').Append(init.Bindings.Count).Append('|');
                    foreach (var binding in init.Bindings)
                    {
                        sb.Append(binding.BindingType).Append(':');
                        TypeToken(sb, binding.Member.DeclaringType);
                        sb.Append('.');
                        Token(sb, binding.Member.Name);
                        sb.Append('=');
                        if (binding is MemberAssignment assignment)
                        {
                            Build(assignment.Expression, sb, parameters);
                        }
                        else
                        {
                            Token(sb, binding.ToString());
                        }
                        sb.Append(';');
                    }
                    sb.Append(')');
                    break;
                case ListInitExpression init:
                    sb.Append("LI(");
                    Build(init.NewExpression, sb, parameters);
                    sb.Append('|').Append(init.Initializers.Count).Append('|');
                    foreach (var initializer in init.Initializers)
                    {
                        MethodToken(sb, initializer.AddMethod);
                        sb.Append(initializer.Arguments.Count).Append(':');
                        foreach (var argument in initializer.Arguments)
                        {
                            Build(argument, sb, parameters);
                            sb.Append(';');
                        }
                    }
                    sb.Append(')');
                    break;
                case IndexExpression index:
                    sb.Append("I(");
                    TypeToken(sb, index.Type);
                    sb.Append(':');
                    TypeToken(sb, index.Indexer?.DeclaringType);
                    sb.Append('.');
                    Token(sb, index.Indexer?.Name);
                    sb.Append(':');
                    if (index.Object is not null)
                    {
                        Build(index.Object, sb, parameters);
                    }
                    else
                    {
                        sb.Append("null");
                    }
                    sb.Append('|').Append(index.Arguments.Count).Append('|');
                    foreach (var argument in index.Arguments)
                    {
                        Build(argument, sb, parameters);
                        sb.Append(';');
                    }
                    sb.Append(')');
                    break;
                case InvocationExpression invoke:
                    sb.Append("Inv(");
                    Build(invoke.Expression, sb, parameters);
                    sb.Append('|').Append(invoke.Arguments.Count).Append('|');
                    foreach (var argument in invoke.Arguments)
                    {
                        Build(argument, sb, parameters);
                        sb.Append(';');
                    }
                    sb.Append(')');
                    break;
                case TypeBinaryExpression check:
                    sb.Append("TB(").Append(check.NodeType).Append(':');
                    TypeToken(sb, check.TypeOperand);
                    sb.Append(':');
                    Build(check.Expression, sb, parameters);
                    sb.Append(')');
                    break;
                case DefaultExpression d:
                    sb.Append("D(");
                    TypeToken(sb, d.Type);
                    sb.Append(')');
                    break;
                case SwitchExpression s:
                    sb.Append("S(");
                    TypeToken(sb, s.Type);
                    sb.Append('|');
                    MethodToken(sb, s.Comparison);
                    sb.Append('|');
                    Build(s.SwitchValue, sb, parameters);
                    sb.Append('|').Append(s.Cases.Count).Append('|');
                    foreach (var arm in s.Cases)
                    {
                        sb.Append(arm.TestValues.Count).Append(':');
                        foreach (var value in arm.TestValues)
                        {
                            Build(value, sb, parameters);
                            sb.Append(',');
                        }
                        sb.Append("->");
                        Build(arm.Body, sb, parameters);
                        sb.Append(';');
                    }
                    sb.Append("default:");
                    if (s.DefaultBody is not null)
                    {
                        Build(s.DefaultBody, sb, parameters);
                    }
                    sb.Append(')');
                    break;
                default:
                    sb.Append(e.NodeType).Append(':');
                    TypeToken(sb, e.Type);
                    sb.Append(':');
                    Token(sb, e.ToString());
                    break;
            }
        }

        private static bool IsCaptureConstant(ConstantExpression c) => IsCaptureValue(c.Value);

        internal static bool IsCaptureValue(object? value) => value switch
        {
            null => false,
            string or Type or decimal or DateTime or DateTimeOffset or Guid or DateOnly or TimeOnly => false,
            _ when value.GetType().IsPrimitive || value.GetType().IsEnum => false,
            _ => true,
        };

        private static void Literal(StringBuilder sb, object? value)
        {
            if (value is null)
            {
                sb.Append("null");
                return;
            }
            TypeToken(sb, value.GetType());
            sb.Append(':');
            switch (value)
            {
                case Type declared:
                    sb.Append("type");
                    TypeToken(sb, declared);
                    break;
                case string s:
                    sb.Append("str");
                    Token(sb, s);
                    break;
                case DateTime dateTime:
                    sb.Append("dt");
                    Token(sb, dateTime.ToString("O", CultureInfo.InvariantCulture));
                    break;
                case DateTimeOffset offset:
                    sb.Append("dto");
                    Token(sb, offset.ToString("O", CultureInfo.InvariantCulture));
                    break;
                case DateOnly date:
                    sb.Append("date");
                    Token(sb, date.ToString("O", CultureInfo.InvariantCulture));
                    break;
                case TimeOnly time:
                    sb.Append("time");
                    Token(sb, time.ToString("O", CultureInfo.InvariantCulture));
                    break;
                case Guid guid:
                    sb.Append("guid");
                    Token(sb, guid.ToString("D", CultureInfo.InvariantCulture));
                    break;
                case TimeSpan span:
                    sb.Append("span");
                    Token(sb, span.ToString("c", CultureInfo.InvariantCulture));
                    break;
                case double number:
                    sb.Append("double");
                    Token(sb, number.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case float number:
                    sb.Append("float");
                    Token(sb, number.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case decimal number:
                {
                    sb.Append("decimal");
                    var bits = decimal.GetBits(number);
                    Token(sb, string.Join(',', bits));
                    break;
                }
                case IFormattable formattable:
                    sb.Append("fmt");
                    Token(sb, formattable.ToString(null, CultureInfo.InvariantCulture));
                    break;
                default:
                    sb.Append("obj");
                    Token(sb, value.ToString());
                    break;
            }
        }

        private sealed class CaptureFinder : ExpressionVisitor
        {
            public bool Found { get; private set; }

            protected override Expression VisitConstant(ConstantExpression node)
            {
                if (IsCaptureConstant(node))
                {
                    Found = true;
                }
                return node;
            }
        }
    }
}
