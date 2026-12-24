using System.Globalization;

namespace Aronia.Sqlite;

/// <summary>
/// One numbered script of the system schema (<c>Migrations/*.sql</c>). The file's <c>user_version</c> is the highest one applied, and
/// <c>system_migrations</c> lists them (<see cref="Migrator"/>). The first is a baseline, which makes a new database.
/// </summary>
internal sealed record Migration(int Version, string Name, string Sql)
{
    private const string Prefix = "Aronia.Sqlite.Migrations.";

    public static IReadOnlyList<Migration> All { get; } = Load();

    private static List<Migration> Load()
    {
        var assembly = typeof(Migration).Assembly;
        var scripts = new List<Migration>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            var name = resource[Prefix.Length..^4];
            using var text = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            scripts.Add(new Migration(int.Parse(name.AsSpan(0, name.IndexOf('_', StringComparison.Ordinal)), CultureInfo.InvariantCulture), name, text.ReadToEnd()));
        }
        scripts.Sort((a, b) => a.Version.CompareTo(b.Version));
        // A number may be missing (a script made on another branch, that comes later), but two scripts never share one.
        return scripts.DistinctBy(s => s.Version).Count() == scripts.Count ? scripts
            : throw new InvalidOperationException("Two SQLite migrations have the same number.");
    }
}
