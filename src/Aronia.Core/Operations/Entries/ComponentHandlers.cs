using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;

namespace Aronia.Operations.Entries;

/// <summary>
/// components.extract (docs/spec/03-content-model.md#components): an embedded component becomes a shared component
/// entry, and a reference to it takes its place under the same key. Both writes go to the same target, in one
/// transaction, through the create and update handlers, so every rule of a write holds.
/// </summary>
internal sealed class ExtractComponentHandler : IOperationHandler<ExtractComponent, ComponentResult>
{
    public async ValueTask<ComponentResult> Handle(ExtractComponent op, OperationContext ctx, CancellationToken ct)
    {
        // The entry (and the write target) are locked before the first write (ADR 0022): the create comes first.
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale ?? op.Entry.Locale);
        var view = loaded.CurrentFields(locale);
        if (FieldOps.FindComponent(loaded.Type, view, op.Key) is not var (path, component))
        {
            throw Fail.NotFound(NotFoundReason.Component, $"The entry has no component with the key '{op.Key}'.", "Read the entry and use a key it returns.");
        }
        if (component["ref"] is JsonValue)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"The component '{op.Key}' is already shared.", "Use components.inline to embed a copy instead.");
        }
        var typeKey = (string)component["type"]!;
        if (ctx.Schema.FindType(typeKey) is not { CanBeEntry: true } componentType)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{typeKey}' components can't be shared: the type isn't standalone.",
                "Mark the component type Standalone = true in the model to share its components.");
        }
        var fields = (JsonObject)(component["fields"]?.DeepClone() ?? new JsonObject());
        var created = await new CreateEntryHandler().Handle(new CreateEntry
        {
            Type = componentType.Key,
            Fields = fields,
            Locale = componentType.HasVariants ? locale : null,
            Changeset = op.Changeset,
            Target = op.Target,
        }, ctx, ct).ConfigureAwait(false);
        var written = await new UpdateEntryHandler().Handle(new UpdateEntry
        {
            Entry = new EntryRef(loaded.Entry.Id),
            Locale = locale,
            Set = new JsonObject { [path] = new JsonObject { ["key"] = op.Key, ["type"] = componentType.Key, ["ref"] = created.Entry.Id.ToString() } },
            Changeset = op.Changeset,
            Target = op.Target,
        }, ctx, ct).ConfigureAwait(false);
        return new ComponentResult(written, created.Entry.Id, path);
    }
}

/// <summary>components.inline: a shared component reference becomes an embedded copy of the shared entry's fields.</summary>
internal sealed class InlineComponentHandler : IOperationHandler<InlineComponent, ComponentResult>
{
    public async ValueTask<ComponentResult> Handle(InlineComponent op, OperationContext ctx, CancellationToken ct)
    {
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale ?? op.Entry.Locale);
        // The authoring read carries each shared component's fields (as published), which is what gets embedded.
        var read = await new GetEntryHandler().Handle(new GetEntry { Entry = new EntryRef(loaded.Entry.Id), Locale = locale, Changeset = target.Layer }, ctx, ct)
            .ConfigureAwait(false);
        if (FieldOps.FindComponent(loaded.Type, read.Fields, op.Key) is not var (path, component))
        {
            throw Fail.NotFound(NotFoundReason.Component, $"The entry has no component with the key '{op.Key}'.", "Read the entry and use a key it returns.");
        }
        if (component["ref"] is JsonValue left && Guid.TryParse(left.ToString(), out var stored) && ctx.Schema.FindType((string?)component["type"] ?? "") is { } type)
        {
            // Left as stored: the entry has more shared components, or more in them, than a read expands. This one is read by itself.
            var load = EntryLoader.StubLoader(ctx, loaded.Entry.SiteId, locale ?? EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId));
            var entry = (await load([stored], [stored], ct).ConfigureAwait(false)).GetValueOrDefault(stored);
            component.Remove("ref");
            component["sys"] = new JsonObject { ["ref"] = stored.ToString() };
            component["fields"] = entry?.Fields is { } published ? type.Upgrade(published) : null;
        }
        if (component["sys"]?["ref"] is not JsonValue reference || !Guid.TryParse(reference.ToString(), out var shared))
        {
            throw Fail.Usage(UsageReason.NotSupported, $"The component '{op.Key}' is embedded already.", "Use components.extract to share it instead.");
        }
        var fields = (JsonObject)(component["fields"]?.DeepClone() ?? new JsonObject());
        var written = await UpdateEntryHandler.ApplyAsync(new UpdateEntry
        {
            Entry = new EntryRef(loaded.Entry.Id),
            Locale = locale,
            Set = new JsonObject { [path] = new JsonObject { ["key"] = op.Key, ["type"] = component["type"]!.DeepClone(), ["fields"] = fields } },
            Changeset = op.Changeset,
            Target = op.Target,
        }, ctx, ct, exactRevision: false, stored: read.Fields).ConfigureAwait(false);
        return new ComponentResult(written, shared, path);
    }
}
