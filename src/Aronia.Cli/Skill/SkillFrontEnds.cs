using System.Text.Json;
using System.Xml.Linq;
using Aronia.Cli.Config;

namespace Aronia.Cli.Skill;

/// <summary>The project's front end, from its files; <see cref="Unknown"/> keeps the short pointer instead of guessing.</summary>
internal enum SkillFrontEnd
{
    Unknown,
    None,
    TanStack,
    Astro,
    Razor,
}

/// <summary>Reads a project's front end from package.json dependencies and csproj references.</summary>
internal static class SkillFrontEnds
{
    private static readonly string[] Sections = ["dependencies", "devDependencies", "peerDependencies", "optionalDependencies"];

    public static SkillFrontEnd Detect(ProjectConfig? config)
    {
        if (config is null) return SkillFrontEnd.Unknown;
        var root = GitRoot(config.Directory) ?? config.Directory;
        var folders = Folders(config, root);
        var found = new HashSet<SkillFrontEnd>();
        foreach (var folder in folders)
        {
            var package = Path.Combine(folder, "package.json");
            if (File.Exists(package))
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(package));
                    if (json.RootElement.ValueKind != JsonValueKind.Object) return SkillFrontEnd.Unknown;
                    var names = Sections
                        .Where(section => json.RootElement.TryGetProperty(section, out var dependencies) && dependencies.ValueKind == JsonValueKind.Object)
                        .SelectMany(section => json.RootElement.GetProperty(section).EnumerateObject().Select(property => property.Name))
                        .ToHashSet(StringComparer.Ordinal);
                    if (names.Contains("@aronia-cms/astro")) found.Add(SkillFrontEnd.Astro);
                    if (names.Contains("@aronia-cms/tanstack-start") || names.Contains("@aronia-cms/react")) found.Add(SkillFrontEnd.TanStack);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    return SkillFrontEnd.Unknown;
                }
            }
            try
            {
                if (Directory.EnumerateFiles(folder, "*.csproj").Any(CsprojIsRazor)) found.Add(SkillFrontEnd.Razor);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return SkillFrontEnd.Unknown;
            }
        }
        var any = folders.Any(folder => File.Exists(Path.Combine(folder, "package.json")));
        return found.Count == 1 ? found.First()
            : found.Count > 1 || any || config.DevWeb is not null || config.CodegenOutput is not null ? SkillFrontEnd.Unknown : SkillFrontEnd.None;
    }

    private static List<string> Folders(ProjectConfig config, string root)
    {
        var folders = new List<string>();
        void Add(string? path)
        {
            if (path is null || !Inside(root, path) || !Directory.Exists(path)) return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!folders.Contains(full, StringComparer.Ordinal)) folders.Add(full);
        }
        void AddRange(IEnumerable<string?> paths) { foreach (var path in paths) Add(path); }
        if (config.DevHost is not null) Add(config.DevHost);
        else
        {
            Add(config.Directory);
            try { AddRange(Directory.EnumerateDirectories(config.Directory).Where(child => Path.GetFileName(child) is not ("bin" or "obj" or "node_modules"))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        AddRange([config.DevWeb, Path.Combine(config.Directory, "web"), Path.Combine(config.Directory, "web-astro")]);
        for (var path = config.CodegenOutput is null ? null : Path.GetDirectoryName(config.CodegenOutput); path is not null && Inside(root, path); path = Path.GetDirectoryName(path)) Add(path);
        return folders;
    }

    private static bool CsprojIsRazor(string file)
    {
        try
        {
            return XDocument.Load(file).Descendants().Any(element =>
                (element.Name.LocalName == "AroniaRazorProject" && string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                || (element.Name.LocalName is "PackageReference" or "ProjectReference"
                    && ((string?)element.Attribute("Include") ?? (string?)element.Attribute("Update"))?.Trim() is { Length: > 0 } include
                    && (element.Name.LocalName == "PackageReference"
                        ? string.Equals(include, "Aronia.Razor", StringComparison.OrdinalIgnoreCase)
                        : string.Equals(Path.GetFileNameWithoutExtension(include.Replace('\\', '/')), "Aronia.Razor", StringComparison.OrdinalIgnoreCase))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException) { return false; }
    }

    internal static string? GitRoot(string directory)
    {
        for (var dir = new DirectoryInfo(directory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git"))) return dir.FullName;
        }
        return null;
    }

    internal static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.Ordinal);

    internal static bool Inside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }
}
