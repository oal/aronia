namespace Aronia.Reading;

/// <summary>
/// Names a reference that what renders an entry or a component needs whole, so reading it finds
/// <see cref="Ref{T}.Entry"/>. Put it on a template, for the entry it renders, or on a component view, for the component
/// it renders wherever that component is in the entry read:
/// <c>[Include(nameof(Article.Author))]</c>. Each further name goes a level deeper
/// (<c>[Include("Author", "Company")]</c> reads the author and the author's company), through plain objects and
/// components too (<c>[Include("Seo", "Publisher")]</c>). At most three references deep, as in the Query API.
/// Titles, URLs and an asset's file are there without it.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class IncludeAttribute(params string[] path) : Attribute
{
    /// <summary>Property names, from the entry or component down.</summary>
    public IReadOnlyList<string> Path { get; } = path;
}
