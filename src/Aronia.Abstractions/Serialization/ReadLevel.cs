using System.ComponentModel;
using System.Text.Json.Nodes;

namespace Aronia.Serialization;

/// <summary>
/// One level of a read of the query engine while it becomes model instances: an entry, or a plain object or component
/// inside one. It knows the read's selection, so a reference that wasn't included is never taken for one whose target
/// isn't live. The query engine's typed reads implement it; model code never sees it.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class ReadLevel
{
    /// <summary>The level inside a plain object or component field; <paramref name="component"/> is the component's type key.</summary>
    public abstract ReadLevel Inside(string field, string? component);

    /// <summary>Whether the read included the references of a field.</summary>
    public abstract bool Includes(string field);

    /// <summary>Reads an included reference's target, or null when the model has no such type.</summary>
    public abstract object? ReadEntry(string field, string type, JsonObject fields);

    /// <summary>What reading the entry of a reference that wasn't included throws.</summary>
    public abstract NotIncludedException NotIncluded(string field);

    /// <summary>
    /// Whether the code's model allows a component of this type in a field (and, when <paramref name="shared"/>, as a
    /// shared one). Content may still hold one whose type was removed: a read leaves it out.
    /// </summary>
    public virtual bool AllowsComponent(string field, string type, bool shared) => true;

    /// <summary>Whether the code's enum has the member a field's value names: one that was removed reads as no value.</summary>
    public virtual bool HasMember(string field, string member) => true;

    /// <summary>A component embedded in a rich-text field as an instance, or null when the field's model doesn't allow its type.</summary>
    public virtual object? ReadComponent(string field, string type, JsonObject fields) => null;

    /// <summary>A rich-text field's value without what the read resolved in it (a link's title and URL, a shared component's fields): what was written.</summary>
    public virtual JsonObject Authored(string field, JsonObject document) => (JsonObject)document.DeepClone();
}
