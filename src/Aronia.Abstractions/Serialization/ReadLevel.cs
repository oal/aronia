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
}
