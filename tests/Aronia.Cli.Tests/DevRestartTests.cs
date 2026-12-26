using System.Net;
using System.Net.Sockets;
using Aronia.Cli.Commands;

namespace Aronia.Cli.Tests;

/// <summary>
/// <c>aronia dev</c> and builds that don't get to end. A build stopped while it writes the host's apphost leaves an empty
/// file that later builds take as up to date, so the host never starts until it is deleted.
/// </summary>
public sealed class DevRestartTests
{
    /// <summary>
    /// The first build finds another site in the model while it is writing the apphost, and stays there until it is stopped
    /// (a real one is there for a moment). Runs the real <c>dotnet watch</c>, with the repository's SDK, and reads nothing it prints.
    /// </summary>
    [Fact]
    public async Task A_site_that_changes_during_the_first_build_restarts_a_host_that_starts()
    {
        using var cli = new CliHarness();
        var url = $"http://localhost:{FreePort()}";
        cli.Write("aronia.json", $$"""
            { "environments": { "local": { "url": "{{url}}" } }, "model": "Model", "dev": { "host": "Site.Cms", "storage": "sqlite" } }
            """);
        cli.Write("global.json", File.ReadAllText(Repo.PathOf("global.json")));
        cli.Write("Model/aronia.schema.json", Manifest("main"));
        cli.Write("shop.json", Manifest("shop"));
        cli.Write("Site.Cms/Site.Cms.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <Target Name="ChangeTheSiteWhileTheAppHostIsWritten" AfterTargets="CoreCompile"
                      Condition="'$(DesignTimeBuild)' != 'true' and !Exists('obj/changed')">
                <PropertyGroup>
                  <AppHostName>apphost</AppHostName>
                  <AppHostName Condition="'$(OS)' == 'Windows_NT'">apphost.exe</AppHostName>
                </PropertyGroup>
                <Touch Files="obj/changed;$(IntermediateOutputPath)$(AppHostName)" AlwaysCreate="true" />
                <Copy SourceFiles="../shop.json" DestinationFiles="../Model/aronia.schema.json" />
                <Exec Command="sleep 170" Condition="'$(OS)' != 'Windows_NT'" />
                <Exec Command="ping -n 170 127.0.0.1 >nul" Condition="'$(OS)' == 'Windows_NT'" />
              </Target>
            </Project>
            """);
        // As the real host does, it refuses settings for a site the model doesn't have.
        cli.Write("Site.Cms/Program.cs", """
            if (Environment.GetEnvironmentVariable("Aronia__Sites__shop__Origin") is null)
            {
                Console.WriteLine("No such site.");
                return 1;
            }
            using var listener = new System.Net.HttpListener();
            var expected = Environment.GetEnvironmentVariable("Aronia__Authoring__DevelopmentToken");
            listener.Prefixes.Add(args[1] + "/");
            listener.Start();
            while (true)
            {
                var request = await listener.GetContextAsync();
                if (request.Request.Url!.AbsolutePath == "/health/ready")
                {
                    request.Response.StatusCode = 200;
                }
                else if (request.Request.Url.AbsolutePath == "/api/authoring/v1/meta"
                    && request.Request.Headers["Authorization"] == "Bearer " + expected)
                {
                    request.Response.StatusCode = 200;
                    request.Response.ContentType = "application/json";
                    var body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { environment = "development", actor = new { id = "local-developer" } });
                    await request.Response.OutputStream.WriteAsync(body);
                }
                else
                {
                    request.Response.StatusCode = 404;
                }
                request.Response.Close();
            }
            """);

        using var stderr = new StringWriter();
        var error = TextWriter.Synchronized(stderr);
        string Log()
        {
            lock (error)
            {
                return stderr.ToString();
            }
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromMinutes(3));
        var dev = AroniaCli.RunAsync(["dev"], cli.Context(TextWriter.Null, error), stop.Token);
        while (!dev.IsCompleted && !Log().Contains("Running. Press Ctrl+C", StringComparison.Ordinal))
        {
            await Task.WhenAny(dev, Task.Delay(200, CancellationToken.None));
        }
        await stop.CancelAsync();
        await dev;

        var log = Log();
        Assert.True(log.Contains("Running. Press Ctrl+C", StringComparison.Ordinal), log);
        Assert.Contains("the model's site changed from 'main' to 'shop'", log, StringComparison.Ordinal);
        Assert.Contains($"Host: removed Site.Cms/obj/Debug/net10.0/{AppHost}, which an interrupted build left unfinished.", log, StringComparison.Ordinal);
    }

    [Fact]
    public void What_an_interrupted_build_left_is_removed_and_finished_files_stay()
    {
        using var cli = new CliHarness();
        var project = Path.Combine(cli.Directory, "Site.Cms");
        Assert.Empty(UnfinishedBuild.RemoveFiles(project));

        var copy = OperatingSystem.IsWindows() ? "Site.Cms.exe" : "Site.Cms";
        List<string> unfinished =
        [
            cli.Write($"Site.Cms/obj/Debug/net10.0/{AppHost}", ""),
            cli.Write($"Site.Cms/obj/Debug/net10.0/linux-x64/{AppHost}", ""),
            cli.Write("Site.Cms/obj/Debug/net10.0/rjsmrazor.dswa.cache.json", ""),
            cli.Write($"Site.Cms/bin/Debug/net10.0/{copy}", ""),
            cli.Write("Site.Cms/bin/Debug/net10.0/Site.Cms.deps.json", ""),
            cli.Write("Site.Cms/bin/Debug/net10.0/Site.Cms.runtimeconfig.json", ""),
            cli.Write("Site.Cms/bin/Debug/net10.0/Site.Cms.staticwebassets.endpoints.json", ""),
            cli.Write($"Site.Cms/bin/Debug/net10.0/linux-x64/{copy}", ""),
        ];
        var finished = cli.Write($"Site.Cms/obj/Release/net10.0/{AppHost}", "finished");
        var finishedCopy = cli.Write($"Site.Cms/bin/Release/net10.0/{copy}", "finished");
        List<string> others =
        [
            finished,
            finishedCopy,
            cli.Write("Site.Cms/bin/Release/net10.0/Site.Cms.deps.json", "{}"),
            // Empty in a finished build too.
            cli.Write("Site.Cms/obj/Debug/net10.0/Site.Cms.csproj.Up2Date", ""),
            cli.Write("Site.Cms/obj/marker", ""),
            cli.Write("Site.Cms/bin/Debug/net10.0/marker", ""),
            cli.Write("Site.Cms/obj/Debug/net10.0/Site.Cms.dll", "finished"),
            cli.Write("Site.Cms/obj/Debug/net10.0/linux-x64/Site.Cms.dll", "finished"),
            cli.Write("Site.Cms/obj/Release/net10.0/Site.Cms.dll", "finished"),
            // The project's own files, copied to the output or put there.
            cli.Write("Site.Cms/bin/Debug/net10.0/empty.json", ""),
            cli.Write("Site.Cms/bin/Debug/net10.0/data/Site.Cms.deps.json", ""),
            cli.Write("Site.Cms/bin/notes.json", ""),
            // Not the host's build.
            cli.Write("Site.Cms/wwwroot/empty.json", ""),
            cli.Write($"Model/obj/Debug/net10.0/{AppHost}", ""),
        ];
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode readWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(finished, readWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(finishedCopy, readWrite | UnixFileMode.UserExecute);
            // Written, and stopped before it was made executable.
            var notExecutable = cli.Write($"Site.Cms/obj/Debug/net9.0/{AppHost}", "finished");
            File.SetUnixFileMode(notExecutable, readWrite);
            unfinished.Add(notExecutable);
        }

        Assert.Equal(unfinished.Select(Path.GetFullPath).Order(StringComparer.Ordinal), UnfinishedBuild.RemoveFiles(project).Order(StringComparer.Ordinal));
        Assert.All(unfinished, path => Assert.False(File.Exists(path)));
        Assert.All(others, path => Assert.True(File.Exists(path)));
        Assert.Empty(UnfinishedBuild.RemoveFiles(project));
    }

    [Fact]
    public void Links_are_not_followed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Making a link needs a right there that a test run may not have.");
        using var cli = new CliHarness();
        var project = Path.Combine(cli.Directory, "Site.Cms");
        cli.Write("Site.Cms/obj/Debug/net10.0/Site.Cms.dll", "finished");
        cli.Write("Site.Cms/obj/Release/net10.0/Site.Cms.dll", "finished");
        var unfinished = cli.Write("Site.Cms/bin/Release/net10.0/Site.Cms.deps.json", "");
        List<string> others =
        [
            cli.Write("Site.Cms/empty.json", ""),
            cli.Write("out/net10.0/Site.Cms.deps.json", ""),
            cli.Write("out/empty.json", ""),
        ];
        // An output folder that is a link, and links in obj and bin that lead out, or round and round.
        Directory.CreateSymbolicLink(Path.Combine(project, "bin", "Debug"), "../../out");
        Directory.CreateSymbolicLink(Path.Combine(project, "bin", "loop"), "..");
        Directory.CreateSymbolicLink(Path.Combine(project, "obj", "loop"), "..");
        Directory.CreateSymbolicLink(Path.Combine(project, "obj", "Debug", "link"), "../../../out");

        Assert.Equal([unfinished], UnfinishedBuild.RemoveFiles(project));
        Assert.All(others, path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData("obj")]
    [InlineData("bin")]
    public void An_obj_or_bin_that_is_a_link_is_left_alone(string folder)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Making a link needs a right there that a test run may not have.");
        using var cli = new CliHarness();
        var project = Path.Combine(cli.Directory, "Site.Cms");
        cli.Write("Site.Cms/obj/Debug/net10.0/Site.Cms.dll", "finished");
        cli.Write($"Site.Cms/{folder}/Debug/net10.0/Site.Cms.deps.json", "");
        var moved = Path.Combine(cli.Directory, "moved");
        Directory.Move(Path.Combine(project, folder), moved);
        Directory.CreateSymbolicLink(Path.Combine(project, folder), "../moved");

        Assert.Empty(UnfinishedBuild.RemoveFiles(project));
        Assert.True(File.Exists(Path.Combine(moved, "Debug", "net10.0", "Site.Cms.deps.json")));
    }

    [Fact]
    public void A_file_that_cannot_be_deleted_does_not_keep_the_others()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            Assert.Skip("A folder without write access keeps its files only on Unix, and not from root.");
            return;
        }
        using var cli = new CliHarness();
        var project = Path.Combine(cli.Directory, "Site.Cms");
        List<string> unfinished =
        [
            cli.Write($"Site.Cms/obj/Debug/net10.0/{AppHost}", ""),
            cli.Write($"Site.Cms/obj/Debug/net8.0/{AppHost}", ""),
            cli.Write($"Site.Cms/obj/Debug/net9.0/{AppHost}", ""),
        ];
        // Each in turn, so one of them is found before the others whatever the order.
        foreach (var held in unfinished)
        {
            unfinished.ForEach(path => File.WriteAllText(path, ""));
            var folder = Path.GetDirectoryName(held)!;
            var mode = File.GetUnixFileMode(folder);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                Assert.Equal(unfinished.Where(path => path != held).Order(StringComparer.Ordinal), UnfinishedBuild.RemoveFiles(project).Order(StringComparer.Ordinal));
            }
            finally
            {
                File.SetUnixFileMode(folder, mode);
            }
        }
    }

    private static string AppHost => OperatingSystem.IsWindows() ? "apphost.exe" : "apphost";

    private static string Manifest(string site) => $$"""
        { "formatVersion": 1, "hash": "sha256:test", "sites": [{ "id": "{{site}}", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" }], "types": [] }
        """;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
