using System.Diagnostics;
using System.Xml.Linq;

namespace Aronia.Cli.Tests;

/// <summary>
/// A host's <c>Data/</c> folder (for a DbContext and its migrations) is code, while what Aronia writes under
/// <c>data/</c> is not part of the project: the exclude and .gitignore patterns name only the database, its side files,
/// uploads and backups, and MSBuild and git still see <c>Data/</c> with both folders there.
/// </summary>
public sealed class TemplateDataFolderTests
{
    private static readonly string[] Projects =
    [
        "templates/Aronia.Templates/content/aronia/AroniaStarter.Cms/AroniaStarter.Cms.csproj",
        "samples/Example.Cms/Example.Cms.csproj",
        "samples/Example.Razor/Example.Razor.csproj",
    ];

    private static readonly string[] IgnoreFiles =
    [
        "templates/Aronia.Templates/content/aronia/.gitignore",
        ".gitignore",
    ];

    private static readonly string[] Excluded = ["data/blobs/**", "data/backups/**", "data/*.db", "data/*.db-*"];

    private static readonly string[] Ignored = ["**/data/blobs/", "**/data/backups/", "**/data/*.db", "**/data/*.db-*"];

    private static readonly string[] HostWrites =
    [
        "data/aronia.db",
        "data/aronia.db-wal",
        "data/aronia.db-shm",
        "data/aronia.db-journal",
        "data/aronia.db-lock",
        "data/aronia.db-wal-replaced",
        "data/aronia.db-before-upgrade-3-to-5",
        "data/site.db",
        "data/site.db-wal",
        "data/blobs/ab/cd/blob.bin",
        "data/blobs/transforms/ab/cd/hash.avif",
        "data/backups/aronia-20260101T000000Z.db",
    ];

    private static string ExcludesIn(string project)
    {
        var file = Repo.PathOf(project.Split('/'));
        var element = XDocument.Load(file).Descendants("DefaultItemExcludes").Single();
        return element.Value;
    }

    [Fact]
    public void Every_host_excludes_only_what_Aronia_writes()
    {
        foreach (var project in Projects)
        {
            var parts = ExcludesIn(project).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(["$(DefaultItemExcludes)", .. Excluded], parts);
        }
    }

    [Fact]
    public void Every_gitignore_ignores_what_Aronia_writes_without_ignoring_code_in_Data()
    {
        foreach (var file in IgnoreFiles)
        {
            var lines = File.ReadAllLines(Repo.PathOf(file.Split('/'))).Select(line => line.Trim()).ToList();
            foreach (var pattern in Ignored)
            {
                Assert.Contains(pattern, lines);
            }
            Assert.DoesNotContain(lines, line => line is "data/" or "data" or "Data/" or "Data");
        }
    }

    [Theory]
    [InlineData("templates/Aronia.Templates/content/aronia/.gitignore", "Example.Cms")]
    [InlineData(".gitignore", "samples/Example.Cms")]
    public void Git_with_core_ignorecase_keeps_Data_and_ignores_data(string gitignore, string host)
    {
        var folder = Directory.CreateTempSubdirectory("aronia-gitignore-").FullName;
        try
        {
            File.Copy(Repo.PathOf(gitignore.Split('/')), Path.Combine(folder, ".gitignore"));
            Directory.CreateDirectory(Path.Combine(folder, host, "Data"));
            var code = Path.Combine(host, "Data", "ShopDb.cs");
            File.WriteAllText(Path.Combine(folder, code), "namespace Example.Cms.Data; public sealed class ShopDb;");
            var written = new List<string>();
            foreach (var path in HostWrites)
            {
                var target = Path.Combine(folder, host, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, "x");
                written.Add($"{host}/{path}");
            }

            Assert.Equal(0, Run("git", folder, "init", "-q", "--initial-branch=main", ".").Exit);

            var kept = Run("git", folder, "-c", "core.ignorecase=true", "check-ignore", "-q", code);
            Assert.True(kept.Exit == 1, $"{gitignore} ignores {code}:\n{kept.Out}{kept.Err}");
            foreach (var path in written)
            {
                var result = Run("git", folder, "-c", "core.ignorecase=true", "check-ignore", "-q", path);
                Assert.True(result.Exit == 0, $"{gitignore} doesn't ignore {path}:\n{result.Out}{result.Err}");
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_excludes_keep_Data_compiled_and_keep_data_out_of_the_publish_output()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-data-folder-").FullName;
        try
        {
            var host = Path.Combine(folder, "host");
            var publish = Path.Combine(folder, "publish");
            Directory.CreateDirectory(host);
            var excludes = ExcludesIn(Projects[0]).Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(host, "Host.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <DefaultItemExcludes>{excludes}</DefaultItemExcludes>
                  </PropertyGroup>
                </Project>
                """);
            Directory.CreateDirectory(Path.Combine(host, "Data"));
            File.WriteAllText(Path.Combine(host, "Data", "ShopDb.cs"), "namespace Host.Data; public sealed partial class ShopDb;");
            File.WriteAllText(Path.Combine(host, "Data", "Shop.DbContext.cs"), "namespace Host.Data; public sealed partial class ShopDb { public const int Two = 2; }");
            File.WriteAllText(Path.Combine(host, "Program.cs"), """
                using Host.Data;
                _ = ShopDb.Two;
                var app = WebApplication.CreateBuilder(args).Build();
                app.Run();
                """);
            // Every kind of file Aronia writes under data/, from both storages, is present as the first start leaves it.
            foreach (var path in HostWrites)
            {
                var target = Path.Combine(host, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, "x");
            }

            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            var result = Run(dotnet, folder, "publish", Path.Combine(host, "Host.csproj"), "-c", "Release", "-o", publish, "-nologo", "--ignore-failed-sources");
            Assert.True(result.Exit == 0, $"dotnet publish failed:\n{result.Out}\n{result.Err}");
            Assert.True(File.Exists(Path.Combine(publish, "Host.dll")), "the publish output has no Host.dll");
            var published = Directory.EnumerateFiles(publish, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(publish, path).Replace('\\', '/'))
                .ToList();
            Assert.DoesNotContain(published, path => path.StartsWith("data/", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static (int Exit, string Out, string Err) Run(string file, string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(180_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{file} {string.Join(' ', arguments)} didn't finish in 180 s");
        }
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
