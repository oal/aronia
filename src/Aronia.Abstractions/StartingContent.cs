using System.Text.Json.Nodes;

namespace Aronia;

/// <summary>Starts a typed starting-content declaration for a content type.</summary>
public static class StartingContent
{
    /// <summary>A builder for <typeparamref name="T"/>'s starting content.</summary>
    public static StartingContent<T> For<T>() where T : class => default;
}

/// <summary>
/// A typed declaration of a content type's starting content (docs/spec/03-content-model.md#starting-content). The source
/// generator reads the static <c>StartingContent</c> property's builder chain from the model's source and writes it into
/// the manifest as <c>types[].startingContent</c>; the builder is never run at build time.
/// </summary>
public readonly struct StartingContent<T> where T : class
{
    /// <summary>
    /// The entry point inside a type's own <c>StartingContent</c> property, where the property's name shadows the
    /// non-generic <see cref="StartingContent"/> type: <c>StartingContent.For&lt;Article&gt;()</c>.
    /// </summary>
    public StartingContent<T> For<TValue>() => default;

    /// <summary>Sets a field's starting value.</summary>
    public StartingContent<T> Set<TValue>(Func<T, TValue> field, TValue value)
    {
        _ = field;
        _ = value;
        return this;
    }

    /// <summary>Sets a slug field's starting value from a string.</summary>
    public StartingContent<T> Set(Func<T, Slug> field, string value)
    {
        _ = field;
        _ = value;
        return this;
    }

    /// <summary>Sets a nullable slug field's starting value from a string.</summary>
    public StartingContent<T> Set(Func<T, Slug?> field, string value)
    {
        _ = field;
        _ = value;
        return this;
    }

    /// <summary>Sets a rich-text field's starting value from Markdown.</summary>
    public StartingContent<T> Markdown(Func<T, RichText> field, string markdown)
    {
        _ = field;
        _ = markdown;
        return this;
    }
}

/// <summary>
/// Markdown for a rich-text field inside a component or plain object initializer, where there is no builder method to
/// call: <c>new FaqItem { Answer = StartingMarkdown.From("## Answer") }</c>. Converts to <see cref="RichText"/> so the
/// initializer is typed; the generator reads the Markdown text from the expression instead of running it.
/// </summary>
public readonly struct StartingMarkdown(string markdown)
{
    /// <summary>The Markdown source.</summary>
    public string Markdown { get; } = markdown;

    /// <summary>Markdown for a nested rich-text value.</summary>
    public static StartingMarkdown From(string markdown) => new(markdown);

    /// <summary>A rich-text input value holding the Markdown, which the core converts as <c>{ "$markdown": … }</c> input.</summary>
    public static implicit operator RichText(StartingMarkdown value) =>
        RichText.FromJson(new JsonObject { ["$markdown"] = value.Markdown });
}
