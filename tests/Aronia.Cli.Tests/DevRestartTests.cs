using System.Net;
using System.Net.Sockets;
using Aronia.Cli.Commands;

namespace Aronia.Cli.Tests;

/// <summary>
/// <c>aronia dev</c> and builds that don't get to end. A build stopped while it writes the host's apphost leaves an empty
/// file that later builds take as up to date, so the host never starts again until someone deletes it.
/// </summary>
public sealed class DevRestartTests
{
    /// <summary>
    /// The first build finds another site in the model while it is writing the apphost (a build that holds the file empty for
    /// some seconds, where a real one takes a moment). Runs the real <c>dotnet watch</c>, whose messages say when a build ends.
    /// </summary>
    [Fact]
    public async Task A_site_that_changes_during_the_first_build_restarts_the_host_once_the_build_is_done()
    {
        using var cli = new CliHarness();
        var url = $"http://localhost:{FreePort()}";
        cli.Write("aronia.json", $$"""
            { "environments": { "local": { "url": "{{url}}" } }, "model": "Model", "dev": { "host": "Site.Cms", "storage": "sqlite" } }
            """);
        cli.Write("Model/aronia.schema.json", Manifest("main"));
        cli.Write("shop.json", Manifest("shop"));
        cli.Write("Site.Cms/Site.Cms.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <Target Name="ChangeTheSiteWhileTheAppHostIsWritten" BeforeTargets="_CreateAppHost" DependsOnTargets="_GetAppHostPaths;CoreCompile"
                      Condition="'$(DesignTimeBuild)' != 'true' and !Exists('obj/changed')">
                <Touch Files="obj/changed;$(AppHostIntermediatePath)" AlwaysCreate="true" />
                <Copy SourceFiles="../shop.json" DestinationFiles="../Model/aronia.schema.json" />
                <Exec Command="sleep 4" Condition="'$(OS)' != 'Windows_NT'" />
                <Exec Command="ping -n 5 127.0.0.1 >nul" Condition="'$(OS)' == 'Windows_NT'" />
                <Delete Files="$(AppHostIntermediatePath)" />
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
            listener.Prefixes.Add(args[1] + "/");
            listener.Start();
            while (true)
            {
                var request = await listener.GetContextAsync();
                request.Response.StatusCode = request.Request.Url!.AbsolutePath == "/health/ready" ? 200 : 404;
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
        // The build it found was left to end: nothing to repair, and no second host before it.
        Assert.DoesNotContain("left unfinished", log, StringComparison.Ordinal);
        var ended = log.IndexOf("Build succeeded", StringComparison.Ordinal);
        Assert.InRange(ended, 0, log.IndexOf("the model's site changed", StringComparison.Ordinal));
        Assert.True(new FileInfo(Path.Combine(cli.Directory, "Site.Cms", "obj", "Debug", "net10.0", OperatingSystem.IsWindows() ? "apphost.exe" : "apphost")).Length > 0);
    }

    [Fact]
    public void A_build_is_running_from_dotnet_watchs_first_word_of_it_to_its_last()
    {
        var build = new HostBuild();
        Assert.True(build.EndAsync().IsCompleted);

        build.Read("dotnet watch 🔨 Building /work/Site.Cms/Site.Cms.csproj ...");
        var first = build.EndAsync();
        build.Read("info: Build succeeded, says the host");
        Assert.False(first.IsCompleted);
        build.Read("dotnet watch 🔨 Build succeeded: /work/Site.Cms/Site.Cms.csproj");
        Assert.True(first.IsCompleted);
        Assert.True(build.EndAsync().IsCompleted);

        // Without emojis (DOTNET_WATCH_SUPPRESS_EMOJIS).
        build.Read("dotnet watch : Building /work/Site.Cms/Site.Cms.csproj ...");
        var second = build.EndAsync();
        Assert.False(second.IsCompleted);
        build.Read("dotnet watch : Build failed: /work/Site.Cms/Site.Cms.csproj");
        Assert.True(second.IsCompleted);
    }

    [Fact]
    public void An_apphost_an_interrupted_build_left_is_removed_and_a_finished_one_stays()
    {
        using var cli = new CliHarness();
        var name = OperatingSystem.IsWindows() ? "apphost.exe" : "apphost";
        var project = Path.Combine(cli.Directory, "Site.Cms");
        Assert.Empty(HostBuild.RemoveUnfinishedAppHosts(project));

        var empty = cli.Write($"Site.Cms/obj/Debug/net10.0/{name}", "");
        var finished = cli.Write($"Site.Cms/obj/Release/net10.0/{name}", "finished");
        var emptyForRuntime = cli.Write($"Site.Cms/obj/Debug/net10.0/linux-x64/{name}", "");
        var other = cli.Write("Site.Cms/obj/Debug/net10.0/Site.Cms.csproj.Up2Date", "");
        List<string> expected = [empty, emptyForRuntime];
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode readWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(finished, readWrite | UnixFileMode.UserExecute);
            // Written, and stopped before it was made executable.
            var notExecutable = cli.Write($"Site.Cms/obj/Debug/net9.0/{name}", "finished");
            File.SetUnixFileMode(notExecutable, readWrite);
            expected.Add(notExecutable);
        }

        Assert.Equal(expected.Order(StringComparer.Ordinal), HostBuild.RemoveUnfinishedAppHosts(project).Order(StringComparer.Ordinal));
        Assert.All(expected, path => Assert.False(File.Exists(path)));
        Assert.True(File.Exists(finished));
        Assert.True(File.Exists(other));
        Assert.Empty(HostBuild.RemoveUnfinishedAppHosts(project));
    }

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
