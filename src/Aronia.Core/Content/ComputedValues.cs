using System.Text.Json.Nodes;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Serialization;

namespace Aronia.Content;

/// <summary>
/// <c>[Computed]</c> values: evaluated by the model's generated code from an entry's complete fields when it is
/// published, stored in its published documents beside the fields, and returned (and typed) with them. Authoring reads
/// and draft documents compute them too, as null when the draft can't be read as the C# type yet. A required value missing inside a retired
/// field, which nobody can fill in, stops neither: there a getter reads null, or a value type's default (<see cref="FieldJson.Lenient"/>).
/// </summary>
public static class ComputedValues
{
    /// <summary>The message on each computed field of a type whose code threw; the problem's detail has the exception's.</summary>
    internal const string NotComputed = "Couldn't be computed";

    /// <summary>
    /// Adds the type's computed values to <paramref name="fields"/> (the entry's fields in the type's shape). With
    /// <paramref name="strict"/>, a value that can't be computed fails with a problem; otherwise it is null.
    /// </summary>
    public static void Add(SchemaRegistry registry, ContentTypeSchema type, JsonObject fields, bool strict)
    {
        if (type.Computed.Count == 0)
        {
            return;
        }
        JsonObject? values = null;
        if (registry.Model.Types.FirstOrDefault(t => t.Key == type.Key) is { HasComputed: true } info)
        {
            try
            {
                if (strict)
                {
                    // Publishing has refused a value missing from a field that is written in the parts it publishes, so what is missing is in a
                    // retired one, or in a part that isn't being published (or, where a plan projects published values again, in any), whose
                    // field was made required since: that holds back only the part's next publish.
                    using (FieldJson.Lenient())
                    {
                        values = info.Compute(fields);
                    }
                }
                else
                {
                    values = info.Compute(fields);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && strict)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "A computed field couldn't be computed",
                    $"'{type.Key}' couldn't compute {string.Join(", ", type.Computed.Select(c => $"'{c.Key}'"))}: {ex.Message}",
                    "Check the fields it is computed from, or the computed property in the model (a value missing from a retired field reads as null there).",
                    [.. type.Computed.Select(c => new ProblemError("/fields/" + c.Key, "fieldInvalid", NotComputed))]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                values = Draft(registry, type, info, fields);
            }
        }
        foreach (var computed in type.Computed)
        {
            fields[computed.Key] = values?[computed.Key]?.DeepClone();
        }
    }

    /// <summary>The computed values of a draft that can't be read as the C# type: null, unless only values in retired fields are missing, as when publishing.</summary>
    private static JsonObject? Draft(SchemaRegistry registry, ContentTypeSchema type, IContentTypeInfo info, JsonObject fields)
    {
        if (FieldValues.Check(type, fields, registry.Schema, patterns: null).Any(i => i.Code == "requiredMissing"))
        {
            return null;
        }
        try
        {
            using (FieldJson.Lenient())
            {
                return info.Compute(fields);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Copies the stored computed values of a published document into fields read in the current shape.</summary>
    public static void Keep(ContentTypeSchema type, JsonObject stored, JsonObject fields)
    {
        foreach (var computed in type.Computed)
        {
            fields[computed.Key] = stored[computed.Key]?.DeepClone();
        }
    }
}
