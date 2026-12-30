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
/// A value the C# type can't read in a retired field is left out of the read too, at every depth and in every locale, while a
/// retired value it can read still reaches the getter (<see cref="RetiredFields.WithoutUnreadable"/>). Nor does
/// an enum member the model no longer has (#407), which is no value: publishing refuses it by the field's own check.
/// </summary>
public static class ComputedValues
{
    /// <summary>The message on each computed field of a type whose code threw; the problem's detail has the exception's.</summary>
    internal const string NotComputed = "Couldn't be computed";

    /// <summary>
    /// Adds the computed values of a draft's (or a read's) <paramref name="fields"/>, the entry's fields in the type's shape: null for those that
    /// can't be computed yet.
    /// </summary>
    public static void AddDraft(SchemaRegistry registry, ContentTypeSchema type, JsonObject fields)
    {
        if (type.Computed.Count == 0)
        {
            return;
        }
        JsonObject? values = null;
        if (Info(registry, type) is { } info)
        {
            try
            {
                values = info.Compute(fields);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                values = Draft(registry, type, info, fields);
            }
        }
        Set(type, fields, values);
    }

    /// <summary>
    /// The computed values of an entry's published <paramref name="fields"/> (in the type's shape) in a locale, or the problem that refuses the
    /// publish when they can't be computed. Validating a publish computes them (<c>Publishing.CheckComputed</c>), and writing its documents takes those.
    /// Null for a type without any.
    /// </summary>
    public static JsonObject? Published(SchemaRegistry registry, ContentTypeSchema type, JsonObject fields, Guid entry, string locale)
    {
        if (type.Computed.Count == 0 || Info(registry, type) is not { } info)
        {
            return null;
        }
        var values = Compute(type, info, fields, out var failure);
        return failure is null ? values : throw Refusal(type, failure, entry, locale);
    }

    /// <summary>
    /// <see cref="Published"/> where a plan projects published values again, or a version overlay builds earlier ones for comparing a changeset, which
    /// nobody can change first (#407): when a value the model's rules refuse since, or can't read (a member that is gone, a missing required one, in a
    /// retired field too), keeps them from being computed they are null, until the entry is published again. A getter that fails on anything else still throws.
    /// </summary>
    public static JsonObject? Projected(SchemaRegistry registry, ContentTypeSchema type, JsonObject fields, Guid entry, string locale)
    {
        var values = TryProject(registry, type, fields, out var failure);
        return failure is null ? values : throw Refusal(type, failure, entry, locale);
    }

    /// <summary><see cref="Projected"/>, with what it would throw about left in <paramref name="failure"/>.</summary>
    internal static JsonObject? TryProject(SchemaRegistry registry, ContentTypeSchema type, JsonObject fields, out Failure? failure)
    {
        failure = null;
        if (type.Computed.Count == 0 || Info(registry, type) is not { } info)
        {
            return null;
        }
        var values = Compute(type, info, fields, out var thrown);
        if (thrown is not null && FieldValues.Check(type, fields, registry.Schema, patterns: null).Count == 0 && Reads(info, fields))
        {
            failure = thrown;
        }
        return values;
    }

    /// <summary>A computation that threw: the fields whose getters did (all of the type's when that can't be told), and what the first threw.</summary>
    internal sealed record Failure(IReadOnlyList<string> Fields, Exception Exception);

    private static JsonObject? Compute(ContentTypeSchema type, IContentTypeInfo info, JsonObject fields, out Failure? failure)
    {
        failure = null;
        Exception thrown;
        try
        {
            // Publishing has refused a value missing from a field that is written in the parts it publishes, so what is missing is in a
            // retired one, or in a part that isn't being published (or, where a plan projects published values again, in any), whose
            // field was made required since: that holds back only the part's next publish.
            using (FieldJson.Lenient(removedMembers: true))
            {
                return info.Compute(fields);
            }
        }
        catch (Exception ex)
        {
            thrown = ex;
        }
        // What the generated reader can't read in a retired field is left out, at every depth; a retired value it can
        // read still reaches the getter. A value it can't read outside them still fails as before.
        if (!ReadsLenient(info, fields)
            && RetiredFields.WithoutUnreadable(type.Schema!, type, fields, copy => ReadsLenient(info, copy)) is { } readable)
        {
            try
            {
                using (FieldJson.Lenient(removedMembers: true))
                {
                    return info.Compute(readable);
                }
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
        }
        var thrownFields = ComputedFailure.Fields(thrown);
        failure = new Failure([.. type.Computed.Select(c => c.Key).Where(k => thrownFields.Count == 0 || thrownFields.Contains(k))], thrown);
        return null;
    }

    private static ProblemException Refusal(ContentTypeSchema type, Failure failure, Guid entry, string locale)
    {
        var variant = type.HasVariants ? locale : null;
        return Fail.Validation(ValidationReason.FieldInvalid, "A computed field couldn't be computed",
            $"'{type.Key}' couldn't compute {string.Join(", ", failure.Fields.Select(f => $"'{f}'"))} of '{entry}'{(variant is null ? "" : $" in '{variant}'")}: {failure.Exception.Message}",
            "Check the fields it is computed from, or the computed property in the model (a value missing from a retired field reads as null there).",
            [.. failure.Fields.Select(f => new ProblemError("/fields/" + f, "fieldInvalid", NotComputed) { Entry = entry, Locale = variant })]);
    }

    /// <summary>Whether the fields can be read as the C# type as they are, with nothing missing or removed read as null.</summary>
    private static bool Reads(IContentTypeInfo info, JsonObject fields)
    {
        try
        {
            info.FromFields(fields);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Whether the fields can be read as the C# type with <see cref="FieldJson.Lenient"/>, as computing them does.</summary>
    private static bool ReadsLenient(IContentTypeInfo info, JsonObject fields)
    {
        try
        {
            using (FieldJson.Lenient(removedMembers: true))
            {
                info.FromFields(fields);
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Puts computed values beside the fields they are computed from: null for one that isn't among them.</summary>
    public static void Set(ContentTypeSchema type, JsonObject fields, JsonObject? values)
    {
        foreach (var computed in type.Computed)
        {
            fields[computed.Key] = values?[computed.Key]?.DeepClone();
        }
    }

    private static IContentTypeInfo? Info(SchemaRegistry registry, ContentTypeSchema type) =>
        registry.Model.Types.FirstOrDefault(t => t.Key == type.Key) is { HasComputed: true } info ? info : null;

    /// <summary>The computed values of a draft that can't be read as the C# type: null, unless only values in retired fields are missing or unreadable, as when publishing.</summary>
    private static JsonObject? Draft(SchemaRegistry registry, ContentTypeSchema type, IContentTypeInfo info, JsonObject fields)
    {
        if (FieldValues.Check(type, fields, registry.Schema, patterns: null).Any(i => i.Code == "requiredMissing"))
        {
            return null;
        }
        return Compute(type, info, fields, out _);
    }

    /// <summary>Copies the stored computed values of a published document into fields read in the current shape.</summary>
    public static void Keep(ContentTypeSchema type, JsonObject stored, JsonObject fields) => Set(type, fields, stored);
}
