using System.Globalization;

namespace Aronia.Sqlite;

/// <summary>One numbered script of the system schema (<c>Migrations/*.sql</c>). The file's <c>user_version</c> is the last one applied.</summary>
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
        return scripts.Select((s, i) => s.Version == i + 1).All(ordered => ordered) ? scripts
            : throw new InvalidOperationException("The SQLite migrations aren't numbered 1, 2, 3 and on.");
    }
}
