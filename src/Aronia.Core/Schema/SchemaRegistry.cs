namespace Aronia.Schema;

/// <summary>
/// The schema the code declares (from the generated content model), and whether storage has applied it.
/// Writes are refused with <c>unavailable</c>/<c>schemaPending</c> until it has. What it says may change between two calls:
/// whoever asks more than once for one piece of work takes the <see cref="View"/> first.
/// </summary>
public sealed class SchemaRegistry
{
    private readonly ContentSchema _code;
    private SchemaView _view;

    public SchemaRegistry(ContentModel model, IReadOnlyList<SiteDefinition> servedSites)
    {
        Model = model;
        _code = ContentSchema.From(model);
        _view = new SchemaView(_code);
        var unknown = servedSites.Where(s => Schema.FindSite(s.Id) is null).Select(s => s.Id).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException($"The site(s) {string.Join(", ", unknown)} aren't declared in the content model.");
        }
        ServedSites = servedSites;
    }

    public ContentModel Model { get; }

    /// <summary>The schema the code declares, parsed once: the host's own model, never a stored or applied manifest.</summary>
    public ContentSchema CodeSchema => _code;

    /// <summary>The sites this host serves (<c>AddSite&lt;T&gt;()</c>).</summary>
    public IReadOnlyList<SiteDefinition> ServedSites { get; }

    public SiteDefinition? FindServedSite(string id) => ServedSites.FirstOrDefault(s => s.Id == id);

    /// <summary>The host's model beside the applied one, as they are now.</summary>
    public SchemaView View => Volatile.Read(ref _view);

    /// <inheritdoc cref="SchemaView.Schema"/>
    public ContentSchema Schema => View.Schema;

    /// <inheritdoc cref="SchemaView.ReadSchema"/>
    public ContentSchema ReadSchema => View.ReadSchema;

    /// <inheritdoc cref="SchemaView.IsApplied"/>
    public bool IsApplied => View.IsApplied;

    /// <inheritdoc cref="SchemaView.IsPending"/>
    public bool IsPending => View.IsPending;

    /// <inheritdoc cref="SchemaView.AppliedHash"/>
    public string AppliedHash => View.AppliedHash;

    /// <inheritdoc cref="SchemaView.IsOlder"/>
    public bool IsOlder => View.IsOlder;

    /// <inheritdoc cref="SchemaView.IsOutdated"/>
    public bool IsOutdated => View.IsOutdated;

    /// <inheritdoc cref="SchemaView.CanRead"/>
    public bool CanRead => View.CanRead;

    /// <inheritdoc cref="SchemaView.AcceptsWork"/>
    public bool AcceptsWork => View.AcceptsWork;

    /// <summary>Puts a view in place: what a schema apply that committed made.</summary>
    internal void Set(SchemaView view) => Volatile.Write(ref _view, view);

    /// <summary>
    /// Puts a view in place unless another came in since <paramref name="from"/> was taken (a schema apply on this host that
    /// committed after the revisions were read): false then, and whoever checks looks again.
    /// </summary>
    internal bool TrySet(SchemaView from, SchemaView view) => ReferenceEquals(Interlocked.CompareExchange(ref _view, view, from), from);
}
