using System.Text.Json.Nodes;
using HotChocolate.Language;

namespace Aronia.GraphQL;

/// <summary>
/// Introspection, in development only (docs/spec/06-api.md#graphql): <c>__schema</c> and <c>__type</c> answered from the
/// generated schema's syntax tree (the same SDL the model build commits as <c>aronia.graphql</c>), so GraphiQL and
/// codegen tools work against a development host. An introspection document runs on its own (its root fields are
/// <c>__schema</c>, <c>__type</c> and <c>__typename</c> only) and isn't validated against the content schema, which has no
/// introspection types; unknown introspection fields come back as null. Outside development front ends read the
/// committed SDL.
/// </summary>
internal static class GraphQLIntrospection
{
    private static readonly string[] BuiltInScalars = ["String", "Int", "Float", "Boolean", "ID"];

    /// <summary>Whether the operation asks for introspection at its root (through fragments too).</summary>
    public static bool Asks(OperationDefinitionNode operation, DocumentNode document) =>
        RootFields(operation.SelectionSet, Fragments(document), []).Any(f => f.Name.Value is "__schema" or "__type");

    private static Dictionary<string, FragmentDefinitionNode> Fragments(DocumentNode document) =>
        document.Definitions.OfType<FragmentDefinitionNode>().GroupBy(f => f.Name.Value, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    // Each fragment is expanded once (the shape check before this bounds the document).
    private static IEnumerable<FieldNode> RootFields(SelectionSetNode set, IReadOnlyDictionary<string, FragmentDefinitionNode> fragments, HashSet<string> seen) =>
        set.Selections.SelectMany(s => s switch
        {
            FieldNode field => [field],
            InlineFragmentNode inline => RootFields(inline.SelectionSet, fragments, seen),
            FragmentSpreadNode spread when fragments.TryGetValue(spread.Name.Value, out var fragment) && seen.Add(spread.Name.Value) => RootFields(fragment.SelectionSet, fragments, seen),
            _ => Enumerable.Empty<FieldNode>(),
        });

    public static JsonObject Run(GraphQLSchema schema, OperationDefinitionNode operation, IReadOnlyDictionary<string, FragmentDefinitionNode> fragments,
        Func<IValueNode, JsonNode?> value, Func<IReadOnlyList<DirectiveNode>, bool> included)
    {
        if (RootFields(operation.SelectionSet, fragments, []).FirstOrDefault(f => f.Name.Value is not ("__schema" or "__type" or "__typename")) is { } other)
        {
            throw new GraphQLError($"Introspection runs in a document of its own: '{other.Name.Value}' can't be asked for beside __schema or __type.", "badDocument").At(other.Location);
        }
        var context = new Context(schema, fragments, value, included);
        var data = new JsonObject();
        foreach (var (key, nodes) in context.Collect([operation.SelectionSet], _ => true))
        {
            var field = nodes[0];
            data[key] = field.Name.Value switch
            {
                "__typename" => "Query",
                "__schema" => context.Project(new SchemaNode(context), nodes),
                "__type" => context.Argument(field, "name") is JsonValue name && name.TryGetValue<string>(out var typeName) && context.Named(typeName) is { } type
                    ? context.Project(type, nodes) : null,
                _ => null,
            };
        }
        return data;
    }

    private sealed class Context(GraphQLSchema schema, IReadOnlyDictionary<string, FragmentDefinitionNode> fragments, Func<IValueNode, JsonNode?> value,
        Func<IReadOnlyList<DirectiveNode>, bool> included)
    {
        public GraphQLSchema Schema { get; } = schema;

        public JsonNode? Argument(FieldNode field, string name) => field.Arguments.FirstOrDefault(a => a.Name.Value == name) is { } a ? value(a.Value) : null;

        public bool IncludeDeprecated(FieldNode field) => Argument(field, "includeDeprecated") is JsonValue v && v.TryGetValue<bool>(out var b) && b;

        public List<(string Key, List<FieldNode> Nodes)> Collect(IEnumerable<SelectionSetNode> sets, Func<string, bool> applies)
        {
            var fields = new List<(string Key, List<FieldNode> Nodes)>();
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            void Walk(SelectionSetNode set)
            {
                foreach (var selection in set.Selections)
                {
                    switch (selection)
                    {
                        case FieldNode field when included(field.Directives):
                        {
                            var key = field.Alias?.Value ?? field.Name.Value;
                            if (index.TryGetValue(key, out var at))
                            {
                                fields[at].Nodes.Add(field);
                            }
                            else
                            {
                                index[key] = fields.Count;
                                fields.Add((key, [field]));
                            }
                            break;
                        }
                        case InlineFragmentNode inline when included(inline.Directives) && (inline.TypeCondition is null || applies(inline.TypeCondition.Name.Value)):
                            Walk(inline.SelectionSet);
                            break;
                        case FragmentSpreadNode spread when included(spread.Directives) && visited.Add(spread.Name.Value)
                            && fragments.TryGetValue(spread.Name.Value, out var fragment) && applies(fragment.TypeCondition.Name.Value):
                            Walk(fragment.SelectionSet);
                            break;
                    }
                }
            }
            foreach (var set in sets)
            {
                Walk(set);
            }
            return fields;
        }

        public JsonNode? Project(object? result, List<FieldNode> nodes) => result switch
        {
            null => null,
            Node node => ProjectNode(node, nodes),
            IEnumerable<Node> list => new JsonArray([.. list.Select(n => (JsonNode)ProjectNode(n, nodes))]),
            IEnumerable<string> strings => new JsonArray([.. strings.Select(s => (JsonNode)s)]),
            string text => text,
            bool flag => flag,
            _ => null,
        };

        private JsonObject ProjectNode(Node node, List<FieldNode> nodes)
        {
            var result = new JsonObject();
            foreach (var (key, fields) in Collect(nodes.Select(n => n.SelectionSet).OfType<SelectionSetNode>(), t => t == node.TypeName))
            {
                var name = fields[0].Name.Value;
                result[key] = name == "__typename" ? node.TypeName : Project(node.Field(name, fields[0]), fields);
            }
            return result;
        }

        /// <summary>A named type as <c>__Type</c>: one the schema defines, or a built-in scalar.</summary>
        public TypeNode? Named(string name) =>
            Schema.Find(name) is { } definition ? new TypeNode(this, definition, null)
            : BuiltInScalars.Contains(name) ? new TypeNode(this, null, name)
            : null;

        public TypeNode Reference(ITypeNode type) => type switch
        {
            NonNullTypeNode nonNull => new TypeNode(this, null, null) { Wrapper = "NON_NULL", Inner = Reference(nonNull.Type) },
            ListTypeNode list => new TypeNode(this, null, null) { Wrapper = "LIST", Inner = Reference(list.Type) },
            NamedTypeNode named => Named(named.Name.Value) ?? new TypeNode(this, null, named.Name.Value),
            _ => throw new InvalidOperationException("An unknown type node."),
        };

        public IEnumerable<TypeNode> Types() =>
            BuiltInScalars.Select(s => new TypeNode(this, null, s))
                .Concat(Schema.Definitions.Where(d => d is not DirectiveDefinitionNode and not SchemaDefinitionNode).Select(d => new TypeNode(this, d, null)));

        public static (bool Deprecated, string? Reason) Deprecation(IReadOnlyList<DirectiveNode> directives)
        {
            var directive = directives.FirstOrDefault(d => d.Name.Value == "deprecated");
            if (directive is null)
            {
                return (false, null);
            }
            var reason = directive.Arguments.FirstOrDefault(a => a.Name.Value == "reason")?.Value is StringValueNode s ? s.Value : "No longer supported";
            return (true, reason);
        }
    }

    private abstract class Node(Context context)
    {
        protected Context Context { get; } = context;

        public abstract string TypeName { get; }

        public abstract object? Field(string name, FieldNode node);
    }

    private sealed class SchemaNode(Context context) : Node(context)
    {
        public override string TypeName => "__Schema";

        public override object? Field(string name, FieldNode node) => name switch
        {
            "description" => "The read-only Query API (docs/spec/06-api.md#graphql).",
            "queryType" => Context.Named("Query"),
            "mutationType" or "subscriptionType" => null,
            "types" => Context.Types().ToList(),
            "directives" => Context.Schema.Document.Definitions.OfType<DirectiveDefinitionNode>().Select(d => new DirectiveNodeView(Context, d)).ToList(),
            _ => null,
        };
    }

    private sealed class TypeNode(Context context, ITypeSystemDefinitionNode? definition, string? scalar) : Node(context)
    {
        public string? Wrapper { get; init; }

        public TypeNode? Inner { get; init; }

        public override string TypeName => "__Type";

        private string? Name => definition is INamedSyntaxNode named ? named.Name.Value : scalar;

        private string Kind => Wrapper ?? definition switch
        {
            ObjectTypeDefinitionNode => "OBJECT",
            InterfaceTypeDefinitionNode => "INTERFACE",
            UnionTypeDefinitionNode => "UNION",
            EnumTypeDefinitionNode => "ENUM",
            InputObjectTypeDefinitionNode => "INPUT_OBJECT",
            _ => "SCALAR",
        };

        private string? Description => Wrapper is not null ? null : definition switch
        {
            ObjectTypeDefinitionNode o => o.Description?.Value,
            InterfaceTypeDefinitionNode i => i.Description?.Value,
            UnionTypeDefinitionNode u => u.Description?.Value,
            EnumTypeDefinitionNode e => e.Description?.Value,
            InputObjectTypeDefinitionNode i => i.Description?.Value,
            ScalarTypeDefinitionNode s => s.Description?.Value,
            _ => null,
        };

        public override object? Field(string name, FieldNode node)
        {
            var deprecated = Context.IncludeDeprecated(node);
            return name switch
            {
                "kind" => Kind,
                "name" => Wrapper is null ? Name : null,
                "description" => Description,
                "specifiedByURL" or "specifiedByUrl" => null,
                "isOneOf" => Kind == "INPUT_OBJECT" ? false : null,
                "ofType" => Inner,
                "fields" => definition switch
                {
                    ObjectTypeDefinitionNode o => o.Fields.Select(f => new FieldView(Context, f)).Where(f => deprecated || !f.Deprecated).ToList(),
                    InterfaceTypeDefinitionNode i => i.Fields.Select(f => new FieldView(Context, f)).Where(f => deprecated || !f.Deprecated).ToList(),
                    _ => null,
                },
                "interfaces" => definition switch
                {
                    ObjectTypeDefinitionNode o => o.Interfaces.Select(i => Context.Reference(i)).ToList(),
                    InterfaceTypeDefinitionNode i => i.Interfaces.Select(t => Context.Reference(t)).ToList(),
                    _ => null,
                },
                "possibleTypes" => definition switch
                {
                    UnionTypeDefinitionNode u => u.Types.Select(t => Context.Reference(t)).ToList(),
                    InterfaceTypeDefinitionNode i => Context.Schema.Definitions.OfType<ObjectTypeDefinitionNode>()
                        .Where(o => o.Interfaces.Any(t => t.Name.Value == i.Name.Value)).Select(o => new TypeNode(Context, o, null)).ToList(),
                    _ => null,
                },
                "enumValues" => definition is EnumTypeDefinitionNode e
                    ? e.Values.Select(v => new EnumValueView(Context, v)).Where(v => deprecated || !v.Deprecated).ToList()
                    : null,
                "inputFields" => definition is InputObjectTypeDefinitionNode input ? input.Fields.Select(f => new InputValueView(Context, f)).ToList() : null,
                _ => null,
            };
        }
    }

    private sealed class FieldView(Context context, FieldDefinitionNode definition) : Node(context)
    {
        public bool Deprecated => Context.Deprecation(definition.Directives).Deprecated;

        public override string TypeName => "__Field";

        public override object? Field(string name, FieldNode node) => name switch
        {
            "name" => definition.Name.Value,
            "description" => definition.Description?.Value,
            "args" => definition.Arguments.Select(a => new InputValueView(Context, a)).ToList(),
            "type" => Context.Reference(definition.Type),
            "isDeprecated" => Deprecated,
            "deprecationReason" => Context.Deprecation(definition.Directives).Reason,
            _ => null,
        };
    }

    private sealed class InputValueView(Context context, InputValueDefinitionNode input) : Node(context)
    {
        public override string TypeName => "__InputValue";

        public override object? Field(string name, FieldNode node) => name switch
        {
            "name" => input.Name.Value,
            "description" => input.Description?.Value,
            "type" => Context.Reference(input.Type),
            "defaultValue" => input.DefaultValue?.ToString(),
            "isDeprecated" => Context.Deprecation(input.Directives).Deprecated,
            "deprecationReason" => Context.Deprecation(input.Directives).Reason,
            _ => null,
        };
    }

    private sealed class EnumValueView(Context context, EnumValueDefinitionNode value) : Node(context)
    {
        public bool Deprecated => Context.Deprecation(value.Directives).Deprecated;

        public override string TypeName => "__EnumValue";

        public override object? Field(string name, FieldNode node) => name switch
        {
            "name" => value.Name.Value,
            "description" => value.Description?.Value,
            "isDeprecated" => Deprecated,
            "deprecationReason" => Context.Deprecation(value.Directives).Reason,
            _ => null,
        };
    }

    private sealed class DirectiveNodeView(Context context, DirectiveDefinitionNode directive) : Node(context)
    {
        public override string TypeName => "__Directive";

        public override object? Field(string name, FieldNode node) => name switch
        {
            "name" => directive.Name.Value,
            "description" => directive.Description?.Value,
            "locations" => directive.Locations.Select(l => l.Value).ToList(),
            "args" => directive.Arguments.Select(a => new InputValueView(Context, a)).ToList(),
            "isRepeatable" => directive.IsRepeatable,
            _ => null,
        };
    }
}
