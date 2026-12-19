using Aronia.Storage;

namespace Aronia.Operations;

/// <summary>
/// Work an operation does before its transaction opens: slow work such as HTTP calls or the blob store's put, done once per
/// call after the executor has authorized and validated it, and handed to the handler as <see cref="OperationContext.Prepared"/>.
/// The handler's transaction then only writes what came of it, so no connection, lock or SQLite writer is held while a remote
/// or a store answers. It writes no content: an upload records its pending file key and touch a blob row in short transactions
/// of its own. Not for anything that needs the transaction's view: what it reads may have changed by the time the handler
/// runs, and the handler checks again what it writes.
/// </summary>
internal interface IOperationPreparer
{
    /// <summary>The operation it prepares (<see cref="OperationDescriptor.Name"/>).</summary>
    string Operation { get; }

    ValueTask<object?> PrepareAsync(object input, PreparationContext context, CancellationToken cancellationToken);
}

/// <summary>What a preparer gets: the actor, whether it is a dry run, storage to read from in a session of its own, and the clock.</summary>
internal sealed record PreparationContext(Actor Actor, bool DryRun, IStorage Storage, TimeProvider Clock);
