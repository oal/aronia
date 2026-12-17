using Aronia.Problems;

namespace Aronia.Schema;

/// <summary>
/// The host's model beside the one the database has applied, at one moment. It never changes: what learns of another applied
/// model makes another view and puts it in the <see cref="SchemaRegistry"/>. A read or an operation takes the view once and
/// keeps it, so that all of it goes by one model (docs/spec/04-schema.md#applying-plans).
/// </summary>
public sealed record SchemaView
{
    internal SchemaView(ContentSchema code)
    {
        Schema = code;
        AppliedHash = code.Hash;
    }

    /// <summary>The host's own model, which reads stored values by the applied one too (<see cref="ContentSchema.Follow"/>).</summary>
    public ContentSchema Schema { get; internal init; }

    /// <summary>The newest applied manifest where it isn't this host's own.</summary>
    internal ContentSchema? Stored { get; init; }

    /// <summary>
    /// The model documents are stored by: the newest applied manifest, alone. What is made for every host from them (search
    /// documents) is made by it, whichever host does that.
    /// </summary>
    public ContentSchema StoredSchema => Stored ?? Schema;

    /// <summary>
    /// The schema the Query API reads with: the code's once it is applied; while a plan is pending (it waits for a
    /// confirmed destructive step), the newest applied manifest, so documents are served in the shape they were stored
    /// in rather than the shape of a plan that hasn't run (docs/spec/04-schema.md#applying-plans).
    /// </summary>
    public ContentSchema ReadSchema => IsApplied ? Schema : Stored ?? Schema;

    /// <summary>Whether the database has applied the code's model, or a newer one it is an ancestor of.</summary>
    public bool IsApplied { get; internal init; }

    /// <summary>Whether the code's schema waits to be applied (writes are <c>unavailable</c>/<c>schemaPending</c>).</summary>
    public bool IsPending => !IsApplied;

    /// <summary>
    /// The hash of the newest manifest the database has applied: the code's own, or a newer one when this host runs
    /// an older (ancestor) model during a rolling deploy.
    /// </summary>
    public string AppliedHash { get; internal init; }

    /// <summary>
    /// Whether the database applied a newer model than this host's: types it added are unknown here, so what isn't known may
    /// be there all the same.
    /// </summary>
    public bool IsOlder => IsApplied && AppliedHash != Schema.Hash;

    /// <summary>
    /// Whether the newer model changed what this host's still reads (a field removed or retyped), so what it shows may be
    /// wrong. Only a host that was running when it was applied gets here: one that starts is refused (a site-only host isn't).
    /// </summary>
    public bool IsOutdated { get; internal init; }

    /// <summary>The revision the view was made from, so a host that checks again knows whether there is another.</summary>
    internal string? Latest { get; init; }

    /// <summary>A site-only host that waits for the host that manages the database to make or migrate it.</summary>
    public bool IsWaiting { get; internal init; }

    /// <summary>Why this version of Aronia can't read the applied manifest; null when it can.</summary>
    internal string? Unreadable { get; init; }

    /// <summary>
    /// Whether content can be read: not by a site-only host that waits for the database, nor while the applied manifest is one
    /// this version of Aronia can't read (docs/spec/02-architecture.md#hosts-on-an-older-model).
    /// </summary>
    public bool CanRead => !IsWaiting && Unreadable is null;

    /// <summary>
    /// Whether this host may change content and do background work: not beside a newer model it is refused a start beside
    /// (<see cref="IsOutdated"/>), nor one it can't read. The hosts on the newer model do the work.
    /// </summary>
    public bool AcceptsWork => !IsOutdated && Unreadable is null;

    /// <summary>Refuses a read as <c>unavailable</c> while <see cref="CanRead"/> is false.</summary>
    public void EnsureReadable()
    {
        if (Unreadable is not null)
        {
            throw UnreadableProblem();
        }
        if (IsWaiting)
        {
            throw Fail.Unavailable(UnavailableReason.SchemaPending, "This host serves the site alone, and waits for the host that manages the database to start with this version.",
                "Start the host with the CMS (Aronia:Roles web,worker) on the same database first.");
        }
    }

    /// <summary>Refuses a write as <c>unavailable</c>/<c>schemaAhead</c> while <see cref="AcceptsWork"/> is false.</summary>
    internal void EnsureAcceptsWork()
    {
        if (Unreadable is not null)
        {
            throw UnreadableProblem();
        }
        if (IsOutdated)
        {
            throw Fail.Unavailable(UnavailableReason.SchemaAhead,
                $"This host's content model ({Schema.Hash}) is older than the schema the database has applied ({AppliedHash}), and the changes since aren't safe to write beside.",
                "Deploy the newer model to this host, or send the request to one that has it.");
        }
    }

    private ProblemException UnreadableProblem() =>
        Fail.Unavailable(UnavailableReason.SchemaAhead, $"The database has applied a content model this version of Aronia can't read: {Unreadable}",
            "Deploy the version of Aronia that applied it to this host too.");
}
