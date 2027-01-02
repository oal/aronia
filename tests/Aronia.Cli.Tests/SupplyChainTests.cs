using System.Text.Json;
using System.Text.RegularExpressions;

namespace Aronia.Cli.Tests;

/// <summary>
/// What the repository pins for building and shipping: the pnpm version, the Docker base images, NuGet audit and the
/// sample configuration. The kitchensink Dockerfiles and the samples are checked as they are checked in.
/// </summary>
public sealed class SupplyChainTests
{
    private static readonly Version MinimumPnpm = new(12, 10, 0);
    private static readonly Version MinimumJsYaml = new(4, 3, 3);

    private static Version VersionOf(string text) => Version.Parse(text.Contains('-') ? text[..text.IndexOf('-')] : text);

    private static string PnpmVersion()
    {
        var root = JsonDocument.Parse(File.ReadAllText(Repo.PathOf("package.json"))).RootElement;
        var manager = root.GetProperty("packageManager").GetString()!;
        Assert.StartsWith("pnpm@", manager, StringComparison.Ordinal);
        return manager["pnpm@".Length..];
    }

    [Fact]
    public void The_workspace_and_the_Dockerfiles_use_a_patched_pnpm_from_one_place()
    {
        var version = PnpmVersion();
        Assert.True(VersionOf(version) >= MinimumPnpm, $"package.json pins pnpm {version}, below {MinimumPnpm} (GHSA-jg5c-8mvg-5wph).");

        var lockFile = File.ReadAllText(Repo.PathOf("pnpm-lock.yaml"));
        Assert.Matches($@"packageManagerDependencies:\s*\n\s+pnpm:\s*\n\s+specifier: {Regex.Escape(version)}\s*\n\s+version: {Regex.Escape(version)}", lockFile);

        foreach (var dockerfile in Directory.EnumerateFiles(Repo.PathOf("deploy", "kitchensink"), "*.Dockerfile"))
        {
            var text = File.ReadAllText(dockerfile);
            Assert.True(!text.Contains("pnpm@", StringComparison.Ordinal), $"'{Path.GetFileName(dockerfile)}' pins pnpm itself instead of reading package.json's packageManager.");
            Assert.Contains("require('./package.json').packageManager", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Docker_base_images_are_pinned_to_digests_and_NuGet_audit_is_not_suppressed()
    {
        foreach (var dockerfile in Directory.EnumerateFiles(Repo.PathOf("deploy", "kitchensink"), "*.Dockerfile"))
        {
            var name = Path.GetFileName(dockerfile);
            var fromLines = File.ReadAllLines(dockerfile).Where(line => line.StartsWith("FROM ", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(fromLines);
            foreach (var line in fromLines)
            {
                Assert.Matches(@"^FROM \S+@sha256:[0-9a-f]{64}( AS \S+)?$", line);
            }
            var text = File.ReadAllText(dockerfile);
            Assert.True(!text.Contains("NU190", StringComparison.Ordinal), $"'{name}' suppresses NuGet audit findings.");
            Assert.True(!text.Contains("WarningsNotAsErrors", StringComparison.Ordinal), $"'{name}' turns warnings into non-errors.");
        }
    }

    [Fact]
    public void The_lock_resolves_js_yaml_at_or_above_the_patched_version()
    {
        var lockFile = File.ReadAllText(Repo.PathOf("pnpm-lock.yaml"));
        var versions = Regex.Matches(lockFile, @"js-yaml(?:@|:\s*)(\d+\.\d+\.\d+)")
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(versions);
        foreach (var version in versions)
        {
            Assert.True(VersionOf(version) >= MinimumJsYaml, $"pnpm-lock.yaml resolves js-yaml {version}, below {MinimumJsYaml} (GHSA-2xrw-5p2q-h55j).");
        }
    }

    [Fact]
    public void The_samples_commit_no_credentials()
    {
        var files = Directory.EnumerateFiles(Repo.PathOf("samples"), "appsettings*.json", SearchOption.AllDirectories)
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "data"))
            .ToArray();
        Assert.NotEmpty(files);
        var problems = new List<string>();
        void Check(JsonElement element, string path, string file)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("DevelopmentToken") && property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 })
                    {
                        problems.Add($"{file}: {path}.DevelopmentToken holds a value.");
                    }
                    Check(property.Value, $"{path}.{property.Name}", file);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Check(item, $"{path}[{index++}]", file);
                }
            }
            else if (element.ValueKind == JsonValueKind.String && element.GetString() is { } value
                && (value.Contains("Password=", StringComparison.OrdinalIgnoreCase) || value.Contains("Pwd=", StringComparison.OrdinalIgnoreCase)))
            {
                problems.Add($"{file}: {path} holds a password.");
            }
        }
        foreach (var file in files)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            Check(document.RootElement, "", Path.GetRelativePath(Repo.Root, file).Replace('\\', '/'));
        }
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }
}
