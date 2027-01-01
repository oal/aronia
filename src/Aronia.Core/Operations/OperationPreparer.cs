using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations;

/// <summary>
/// Work an operation does before its transaction opens: slow work such as HTTP calls or the blob store's put, done once per
/// call after the executor has authorized and validated it, and handed to the handler as <see cref="OperationContext.Prepared"/>
/// (again only when the handler throws a <see cref="StalePreparationException"/>).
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

/// <summary>
/// An <see cref="IOperationPreparer"/> that is built only when its operation first runs, so starting the host doesn't
/// construct the sync clients, uploads or webhooks of operations nothing has called.
/// </summary>
internal sealed class LazyOperationPreparer(string operation, Func<IOperationPreparer> create) : IOperationPreparer
{
    private readonly Lazy<IOperationPreparer> _preparer = new(create, LazyThreadSafetyMode.ExecutionAndPublication);

    public string Operation => operation;

    public ValueTask<object?> PrepareAsync(object input, PreparationContext context, CancellationToken cancellationToken) =>
        _preparer.Value.PrepareAsync(input, context, cancellationToken);
}

/// <summary>
/// Thrown by a handler whose state changed since its preparation read it, before it writes: the executor rolls back, prepares
/// again and runs the handler again, a few times at most; then <paramref name="problem"/> is the answer.
/// </summary>
internal sealed class StalePreparationException(ProblemException problem) : Exception(problem.Message, problem)
{
    public ProblemException Problem { get; } = problem;
}

/// <summary>What a preparer gets: the actor, whether it is a dry run, storage to read from in a session of its own, the clock, and the confirm token's state hash when the call carries one.</summary>
internal sealed record PreparationContext(Actor Actor, bool DryRun, IStorage Storage, TimeProvider Clock, string? ConfirmStateHash = null);
