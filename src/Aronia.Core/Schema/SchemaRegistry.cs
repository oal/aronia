using Aronia.Problems;

namespace Aronia.Schema;

/// <summary>
/// The schema the code declares (from the generated content model), and whether storage has applied it.
/// Writes are refused with <c>unavailable</c>/<c>schemaPending</c> until it has.
/// </summary>
public sealed class SchemaRegistry
{
    private volatile bool _applied;

    public SchemaRegistry(ContentModel model, IReadOnlyList<SiteDefinition> servedSites)
    {
        Model = model;
        Schema = ContentSchema.From(model);
        AppliedHash = Schema.Hash;
        var unknown = servedSites.Where(s => Schema.FindSite(s.Id) is null).Select(s => s.Id).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException($"The site(s) {string.Join(", ", unknown)} aren't declared in the content model.");
        }
        ServedSites = servedSites;
    }

    public ContentModel Model { get; }

    public ContentSchema Schema { get; }

    /// <summary>The sites this host serves (<c>AddSite&lt;T&gt;()</c>).</summary>
    public IReadOnlyList<SiteDefinition> ServedSites { get; }

    public bool IsApplied => _applied;

    /// <summary>
    /// The hash of the newest manifest the database has applied: the code's own, or a newer one when this host runs
    /// an older (ancestor) model during a rolling deploy.
    /// </summary>
    public string AppliedHash { get; private set; } = "";

    public SiteDefinition? FindServedSite(string id) => ServedSites.FirstOrDefault(s => s.Id == id);

    private volatile ContentSchema? _pendingView;

    /// <summary>
    /// The schema the Query API reads with: the code's once it is applied; while a plan is pending (it waits for a
    /// confirmed destructive step), the newest applied manifest, so documents are served in the shape they were stored
    /// in rather than the shape of a plan that hasn't run (docs/spec/04-schema.md#applying-plans).
    /// </summary>
    public ContentSchema ReadSchema => _applied ? Schema : _pendingView ?? Schema;

    /// <summary>Whether the code's schema waits to be applied (writes are <c>unavailable</c>/<c>schemaPending</c>).</summary>
    public bool IsPending => !_applied;

    /// <summary>
    /// Whether content can be read: false only in a site-only host that waits for the host that manages the database to make
    /// or migrate it (docs/spec/02-architecture.md#site-only-hosts-m19).
    /// </summary>
    public bool CanRead { get; internal set; } = true;

    /// <summary>Refuses a read as <c>unavailable</c> while <see cref="CanRead"/> is false.</summary>
    internal void EnsureReadable()
    {
        if (!CanRead)
        {
            throw Fail.Unavailable(UnavailableReason.SchemaPending, "This host serves the site alone, and waits for the host that manages the database to start with this version.",
                "Start the host with the CMS (Aronia:Roles web,worker) on the same database first.");
        }
    }

    /// <summary>
    /// Whether the database applied a newer model than this host's: types it added are unknown here, so what isn't known may
    /// be there all the same.
    /// </summary>
    public bool IsOlder => _applied && AppliedHash != Schema.Hash;

    /// <summary>
    /// Whether the newer model changed what this host's still reads (a field removed or retyped), so what it shows may be
    /// wrong. Only a running site-only host gets here: any other is refused at startup.
    /// </summary>
    public bool IsOutdated { get; internal set; }

    internal void SetPendingView(ContentSchema applied)
    {
        if (!_applied)
        {
            _pendingView = applied;
        }
    }

    internal void MarkApplied(string appliedHash)
    {
        AppliedHash = appliedHash;
        _applied = true;
        _pendingView = null;
    }
}
