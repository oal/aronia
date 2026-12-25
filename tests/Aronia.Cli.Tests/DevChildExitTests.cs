using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Aronia.Cli.Tests;

[CollectionDefinition("DevProcessPath", DisableParallelization = true)]
public sealed class DevProcessPathCollection;

/// <summary>
/// <c>aronia dev</c> notices when a process it started exits after the host was restarted for a model change, and doesn't
/// report a stopped or deliberately restarted host as a failure.
/// </summary>
[Collection("DevProcessPath")]
public sealed class DevChildExitTests
{
    [Fact]
    public async Task The_new_host_exiting_after_a_restart_is_reported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake host and process groups are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var cli = new CliHarness();
        using var fake = FakeProject.Create(cli, node!, FreePort());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (dev, log) = Start(cli, stop.Token);
        try
        {
            await WaitForReadyAsync(fake, 1, dev, log, stop.Token);
            await File.WriteAllTextAsync(Path.Combine(cli.Directory, "Model", "aronia.schema.json"), Manifest("shop"), TestContext.Current.CancellationToken);
            await WaitForReadyAsync(fake, 2, dev, log, stop.Token);
            // The new host dies on its own: aronia dev reports it, not waits forever.
            KillHost(fake, 2);
            var finished = await Task.WhenAny(dev, Task.Delay(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
            if (finished != dev)
            {
                await stop.CancelAsync();
                await dev.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
                Assert.Fail($"aronia dev didn't notice the host that exited after the restart:\n{log()}");
            }
            Assert.NotEqual(0, await dev);
            Assert.Contains("processFailed", log(), StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            await WaitQuietlyAsync(dev);
        }
    }

    [Fact]
    public async Task Stopping_by_Ctrl_C_is_not_a_failure()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake host and process groups are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var cli = new CliHarness();
        using var fake = FakeProject.Create(cli, node!, FreePort());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (dev, log) = Start(cli, stop.Token);
        try
        {
            await WaitForReadyAsync(fake, 1, dev, log, stop.Token);
            await stop.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.DoesNotContain("processFailed", log(), StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            await WaitQuietlyAsync(dev);
        }
    }

    [Fact]
    public async Task A_deliberate_restart_is_not_a_failure()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake host and process groups are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var cli = new CliHarness();
        using var fake = FakeProject.Create(cli, node!, FreePort());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (dev, log) = Start(cli, stop.Token);
        try
        {
            await WaitForReadyAsync(fake, 1, dev, log, stop.Token);
            await File.WriteAllTextAsync(Path.Combine(cli.Directory, "Model", "aronia.schema.json"), Manifest("shop"), TestContext.Current.CancellationToken);
            await WaitForReadyAsync(fake, 2, dev, log, stop.Token);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(dev.IsCompleted, $"aronia dev stopped at a deliberate restart:\n{log()}");
            await stop.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.DoesNotContain("processFailed", log(), StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            await WaitQuietlyAsync(dev);
        }
    }

    [Fact]
    public async Task Two_restarts_in_quick_succession_are_not_failures()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake host and process groups are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var cli = new CliHarness();
        using var fake = FakeProject.Create(cli, node!, FreePort());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (dev, log) = Start(cli, stop.Token);
        try
        {
            await WaitForReadyAsync(fake, 1, dev, log, stop.Token);
            var manifest = Path.Combine(cli.Directory, "Model", "aronia.schema.json");
            await File.WriteAllTextAsync(manifest, Manifest("shop"), TestContext.Current.CancellationToken);
            await WaitForStartedAsync(fake, 2, dev, log, stop.Token);
            // The second change comes while the first restarted host is still being waited for.
            await File.WriteAllTextAsync(manifest, Manifest("third"), TestContext.Current.CancellationToken);
            await WaitForReadyAsync(fake, 3, dev, log, stop.Token);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(dev.IsCompleted, $"aronia dev stopped at two quick restarts:\n{log()}");
            await stop.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.DoesNotContain("processFailed", log(), StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            await WaitQuietlyAsync(dev);
        }
    }

    private sealed class FakeProject(string dir, string oldPath, string? oldDotnetHostPath) : IDisposable
    {
        public string Dir { get; } = dir;

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", oldDotnetHostPath);
        }

        public static FakeProject Create(CliHarness cli, string node, int port)
        {
            var oldPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            var oldHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            return new(CreateProject(cli, node, port), oldPath, oldHost);
        }
    }

    private static string CreateProject(CliHarness cli, string node, int port)
    {
        var state = Path.Combine(cli.Directory, "state");
        Directory.CreateDirectory(state);
        Directory.CreateDirectory(Path.Combine(cli.Directory, "Site.Cms"));
        Directory.CreateDirectory(Path.Combine(cli.Directory, "Model"));
        cli.Write("aronia.json", $$"""
            { "environments": { "local": { "url": "http://localhost:{{port}}" } }, "model": "Model", "dev": { "host": "Site.Cms", "storage": "sqlite" } }
            """);
        WriteManifest(cli, "main");
        var script = Path.Combine(cli.Directory, "fake-host.mjs");
        File.WriteAllText(script, $$"""
            import http from 'node:http';
            import fs from 'node:fs';
            import { spawn } from 'node:child_process';
            const state = {{System.Text.Json.JsonSerializer.Serialize(state)}};
            const urls = process.argv.find((arg) => arg.startsWith('http://localhost:'));
            const port = Number(new URL(urls).port);
            let generation = 1;
            try { generation = Number(fs.readFileSync(state + '/next-generation', 'utf8')) + 1; } catch {}
            fs.writeFileSync(state + '/next-generation', String(generation));
            fs.writeFileSync(`${state}/host-${generation}.pid`, String(process.pid));
            if (generation === 1) {
              // A descendant that ignores SIGTERM holds the first host's process group during the stop grace, so the
              // main loop is between the old host and the new one when it wakes.
              spawn('/bin/sh', ['-c', 'trap "" TERM; while :; do sleep 1; done'], { stdio: 'ignore' });
            }
            process.on('SIGTERM', () => process.exit(0));
            const token = process.env.Aronia__Authoring__DevelopmentToken;
            const server = http.createServer((request, response) => {
              if (request.url === '/health/ready') { response.writeHead(200); response.end('ok'); }
              else if (request.url === '/api/authoring/v1/meta' && request.headers.authorization === `Bearer ${token}`) {
                response.writeHead(200, { 'content-type': 'application/json' });
                response.end(JSON.stringify({ environment: 'development', actor: { id: 'local-developer' } }));
              }
              else { response.writeHead(404); response.end(); }
            });
            server.listen(port, '127.0.0.1', () => fs.writeFileSync(`${state}/host-${generation}.ready`, 'ready'));
            """);
        var fakeDotnet = cli.Write("bin/dotnet", $"#!/bin/sh\nexec '{node}' '{script}' \"$@\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(fakeDotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Environment.SetEnvironmentVariable("PATH", Path.Combine(cli.Directory, "bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", fakeDotnet);
        return state;
    }

    private static (Task<int> Dev, Func<string> Log) Start(CliHarness cli, CancellationToken token)
    {
        var stderr = new StringWriter();
        var error = TextWriter.Synchronized(stderr);
        var output = new StringWriter();
        string Log()
        {
            lock (error)
            {
                return output + "\n" + stderr;
            }
        }
        var dev = AroniaCli.RunAsync(["dev", "--no-seed"], cli.Context(output, error), token);
        return (dev, Log);
    }

    private static void KillHost(FakeProject fake, int generation)
    {
        var pid = int.Parse(File.ReadAllText(Path.Combine(fake.Dir, $"host-{generation}.pid")).Trim());
        using var process = Process.GetProcessById(pid);
        process.Kill();
    }

    private static async Task WaitForStartedAsync(FakeProject fake, int generation, Task<int> dev, Func<string> log, CancellationToken ct)
    {
        await WaitForAsync(() => File.Exists(Path.Combine(fake.Dir, $"host-{generation}.pid")), dev, log, $"host {generation} to start", ct);
    }

    private static async Task WaitForReadyAsync(FakeProject fake, int generation, Task<int> dev, Func<string> log, CancellationToken ct)
    {
        await WaitForAsync(() =>
            {
                if (!File.Exists(Path.Combine(fake.Dir, $"host-{generation}.ready")))
                {
                    return false;
                }
                var text = log();
                if (!text.Contains("Running. Press Ctrl+C", StringComparison.Ordinal))
                {
                    return false;
                }
                const string restarted = "restarting it with the new site settings.";
                var at = generation == 1 ? 0 : text.LastIndexOf(restarted, StringComparison.Ordinal);
                return at >= 0 && text[at..].Contains("Host: ready", StringComparison.Ordinal);
            },
            dev, log, $"host {generation} to be ready", ct);
    }

    private static async Task WaitForAsync(Func<bool> condition, Task<int> dev, Func<string> log, string what, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (dev.IsCompleted)
            {
                throw new InvalidOperationException($"aronia dev ended while waiting for {what}:\n{log()}");
            }
            if (condition())
            {
                return;
            }
            await Task.Delay(50, ct);
        }
        throw new TimeoutException($"Timed out waiting for {what}:\n{log()}");
    }

    private static async Task WaitQuietlyAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
        }
    }

    private static void WriteManifest(CliHarness cli, string site) =>
        File.WriteAllText(Path.Combine(cli.Directory, "Model", "aronia.schema.json"), Manifest(site));

    private static string Manifest(string site) => $$"""
        { "formatVersion": 1, "hash": "sha256:test", "sites": [{ "id": "{{site}}", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" }], "types": [] }
        """;

    private static string? FindOnPath(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
