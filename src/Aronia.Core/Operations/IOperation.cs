namespace Aronia.Operations;

/// <summary>An operation's input. Every operation is a record implementing this.</summary>
public interface IOperation<TResult>;

/// <summary>Runs one operation inside the executor's transaction.</summary>
public interface IOperationHandler<TOperation, TResult> where TOperation : IOperation<TResult>
{
    ValueTask<TResult> Handle(TOperation operation, OperationContext context, CancellationToken cancellationToken);
}

/// <summary>Input checks that go beyond the JSON shape. Problems are returned as <c>usage</c>/<c>badInput</c>.</summary>
public interface IValidatableOperation
{
    IEnumerable<Problems.ProblemError> Validate();
}

/// <summary>A result with a version an HTTP response carries as its <c>ETag</c> (an entry's draft revision, a changeset's row version).</summary>
public interface IVersionedResult
{
    /// <summary>The entity tag, quoted: <c>"7"</c>.</summary>
    string ETag { get; }
}

/// <summary>A result that is a resource a create made: a 201 response's <c>Location</c>, relative to the Authoring API base.</summary>
public interface ICreatedResult
{
    string ResourcePath { get; }
}

/// <summary>
/// A result carrying a secret shown once (a new token, a client or webhook secret, a sign-in link handed to the caller): the executor keeps it
/// without the secret wherever it stores results to answer a retry (idempotency keys, confirm tokens), so a replay
/// answers without it and the secret is never at rest.
/// </summary>
public interface IShownOnceResult
{
    /// <summary>The same result without its secret.</summary>
    object WithoutSecret();
}

/// <summary>
/// A result with words somebody may delete for good: where the executor stores results to answer a retry it keeps only what
/// names the thing, and a replay reads it again, as the caller may read it then.
/// </summary>
internal interface IReadAgainResult
{
    /// <summary>The same result without anything but its identity.</summary>
    object WithoutWords();

    /// <summary>The result of the call with <paramref name="input"/> as things are now, or the problem that it is gone.</summary>
    ValueTask<object> ReadAgainAsync(object input, OperationContext ctx, CancellationToken ct);
}
