using System.Globalization;

namespace Aronia.Sqlite;

/// <summary>
/// The copies of the database from before its upgrades, beside it. Each name says which schema the copy holds and which one the upgrade goes to
/// (<c>aronia.db-before-upgrade-3-to-5</c>): so an upgrade that failed half way finds its copy again and leaves it alone, and one
/// upgrade's copy is never taken for another's.
/// </summary>
internal sealed class UpgradeCopies(string database)
{
    private const string Infix = "-before-upgrade-";
    private readonly string _prefix = Path.GetFileName(database) + Infix;

    public sealed record Copy(string Path, int From, int To)
    {
        public DateTime MadeAt { get; } = File.GetLastWriteTimeUtc(Path);
    }

    public string PathOf(long from, int to) => string.Create(CultureInfo.InvariantCulture, $"{database}{Infix}{from}-to-{to}");

    /// <summary>The copies there are, the one made last first.</summary>
    public List<Copy> List() =>
    [
        .. Directory.EnumerateFiles(Path.GetDirectoryName(database)!, _prefix + "*").Select(Read).OfType<Copy>().OrderByDescending(c => c.MadeAt).ThenByDescending(c => c.From),
    ];

    private Copy? Read(string path) =>
        Path.GetFileName(path)[_prefix.Length..].Split("-to-") is [var from, var to]
        && int.TryParse(from, NumberStyles.None, CultureInfo.InvariantCulture, out var f) && int.TryParse(to, NumberStyles.None, CultureInfo.InvariantCulture, out var t) ? new Copy(path, f, t) : null;

    /// <summary>The copy of an upgrade that stopped with the database at this version. At the version it began with nothing had changed yet, and a new copy is as good or newer.</summary>
    public Copy? OfUnfinished(long version) => List().Find(c => c.From < version && version < c.To);

    /// <summary>A copy from before the upgrade that took the database to a version, if one that knows <paramref name="latest"/> can open it.</summary>
    public Copy? Before(long version, int latest) => List().Find(c => c.From <= latest && version <= c.To);

    /// <summary>Keeps one copy, the last upgrade's, once the database is at its version.</summary>
    /// <param name="unfinished">The copy of an upgrade that had stopped on the way, if one had: it may have aimed at another version.</param>
    public void Finish(Copy? unfinished, int version)
    {
        if (unfinished is not null && unfinished.To != version)
        {
            File.Move(unfinished.Path, PathOf(unfinished.From, version), overwrite: true);
            DatabaseFile.Flush(Path.GetDirectoryName(database)!);
        }
        var kept = unfinished is null ? null : PathOf(unfinished.From, version);
        var copies = List();
        foreach (var copy in copies.Where(c => c.Path != (kept ?? copies[0].Path)))
        {
            File.Delete(copy.Path);
        }
    }

    /// <summary>Removes the copies made before a moment: whoever was deleted since is still in them.</summary>
    public void RemoveOlder(DateTimeOffset than)
    {
        // Also one that was never finished.
        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(database)!, _prefix + "*").Where(p => File.GetLastWriteTimeUtc(p) < than.UtcDateTime))
        {
            File.Delete(path);
        }
    }
}
