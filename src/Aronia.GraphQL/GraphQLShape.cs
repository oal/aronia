using HotChocolate.Language;

namespace Aronia.GraphQL;

/// <summary>
/// The document's shape, checked in one linear walk before validation (docs/spec/06-api.md#graphql): at most
/// <see cref="GraphQLOptions.MaxAliases"/> aliases, and per operation at most <see cref="GraphQLOptions.MaxSelections"/>
/// selections (fields, inline fragments and fragment spreads, with every fragment expanded where it is spread), none
/// deeper than <see cref="GraphQLOptions.MaxDepth"/>. Every selection the walk visits counts, a spread it doesn't follow
/// (a cycle's back edge, an undefined fragment) included, and every visit of a selection set is caused by a counted
/// selection, so the walk does at most <see cref="GraphQLOptions.MaxSelections"/> steps whatever the document: a fragment
/// that spreads others many times over (whose expansion grows exponentially) costs no more than the cap. A fragment
/// cycle isn't followed (validation reports it).
/// </summary>
internal static class GraphQLShape
{
    public static void Check(DocumentNode document, GraphQLOptions options)
    {
        var fragments = new Dictionary<string, FragmentDefinitionNode>(StringComparer.Ordinal);
        foreach (var fragment in document.Definitions.OfType<FragmentDefinitionNode>())
        {
            fragments.TryAdd(fragment.Name.Value, fragment);
        }
        var aliases = 0;
        foreach (var definition in document.Definitions.OfType<IExecutableDefinitionNode>())
        {
            var set = definition switch
            {
                OperationDefinitionNode operation => operation.SelectionSet,
                FragmentDefinitionNode fragment => fragment.SelectionSet,
                _ => null,
            };
            if (set is not null)
            {
                aliases += Aliases(set);
            }
        }
        if (aliases > options.MaxAliases)
        {
            throw new GraphQLError($"The document writes {aliases} aliases; at most {options.MaxAliases} are allowed (Aronia:GraphQL:MaxAliases).", "tooComplex");
        }
        foreach (var operation in document.Definitions.OfType<OperationDefinitionNode>())
        {
            var walk = new Walk(fragments, options);
            walk.Visit(operation.SelectionSet, 1);
        }
    }

    private static int Aliases(SelectionSetNode set)
    {
        var count = 0;
        foreach (var selection in set.Selections)
        {
            switch (selection)
            {
                case FieldNode field:
                    count += field.Alias is null ? 0 : 1;
                    count += field.SelectionSet is { } inner ? Aliases(inner) : 0;
                    break;
                case InlineFragmentNode inline:
                    count += Aliases(inline.SelectionSet);
                    break;
            }
        }
        return count;
    }

    private sealed class Walk(Dictionary<string, FragmentDefinitionNode> fragments, GraphQLOptions options)
    {
        private readonly HashSet<string> _expanding = new(StringComparer.Ordinal);
        private int _selections;

        public void Visit(SelectionSetNode set, int depth)
        {
            foreach (var selection in set.Selections)
            {
                if (++_selections > options.MaxSelections)
                {
                    throw new GraphQLError(
                        $"The operation makes more than {options.MaxSelections} selections (fields and fragments) once its fragments are expanded (Aronia:GraphQL:MaxSelections).",
                        "tooComplex").At(selection.Location);
                }
                switch (selection)
                {
                    case FieldNode field when field.SelectionSet is { } inner:
                        if (depth + 1 > options.MaxDepth)
                        {
                            throw new GraphQLError($"The operation nests selections more than {options.MaxDepth} levels deep (Aronia:GraphQL:MaxDepth).", "tooComplex").At(field.Location);
                        }
                        Visit(inner, depth + 1);
                        break;
                    case InlineFragmentNode inline:
                        Visit(inline.SelectionSet, depth);
                        break;
                    case FragmentSpreadNode spread when fragments.TryGetValue(spread.Name.Value, out var fragment) && _expanding.Add(spread.Name.Value):
                        Visit(fragment.SelectionSet, depth);
                        _expanding.Remove(spread.Name.Value);
                        break;
                }
            }
        }
    }
}
