using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Aronia.Cli.Tests;

/// <summary>
/// Which host <c>aronia dev</c> takes for its own: the one that returns this run's <c>Aronia-Dev-Run</c> header on
/// <c>/health/ready</c>, or one that accepts this run's development token. A project's own token, a
/// <c>*.localhost</c> address or the machine's LAN address must all still count as the host this run started.
/// </summary>
[Collection("DevProcessPath")]
public sealed class DevHostIdentityTests
{
    [Fact]
    public async Task A_host_at_a_subdomain_of_localhost_is_ours_by_its_dev_run_header()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake host and process groups are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var cli = new CliHarness();
        using var fake = FakeProject.Create(cli, node!, $"http://something.localhost:{FreePort()}", sendDevRun: true, statuses: [200], acceptedToken: "own_token_from_config");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (dev, log) = Start(cli, stop.Token);
        try
        {
            await WaitForReadyAsync(fake, dev, log, stop.Token);
            await stop.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.Contains("Host: ready", log(), StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            await WaitQuietlyAsync(dev);
        }
    }

    [Fact]
    public async Task A_host_at_the_lan_address_is_ours_by_its_dev_run_header()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake host and process groups are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        var lan = LanAddress();
        Assert.SkipWhen(lan is null, "No non-loopback IPv4 address to listen on.");
        using var cli = new CliHarness();
        using var fake = FakeProject.Create(cli, node!, $"http://{lan}:{FreePort()}", sendDevRun: true, statuses: [200], acceptedToken: "own_token_from_config");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (dev, log) = Start(cli, stop.Token);
        try
        {
            await WaitForReadyAsync(fake, dev, log, stop.Token);
            await stop.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.Contains("Host: ready", log(), StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            await WaitQuietlyAsync(dev);
        }
    }

    [Fact]
    public async Task A_host_with_its_own_development_token_is_ours_by_its_dev_run_header()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake host and process groups are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var cli = new CliHarness();
        using var fake = FakeProject.Create(cli, node!, $"http://localhost:{FreePort()}", sendDevRun: true, statuses: [200], acceptedToken: "own_token_from_config");
        File.WriteAllText(Path.Combine(cli.Directory, "Site.Cms", "appsettings.Development.json"), """
            { "Aronia": { "Authoring": { "DevelopmentToken": "own_token_from_config" } } }
            """);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (dev, log) = Start(cli, stop.Token);
        try
        {
            await WaitForReadyAsync(fake, dev, log, stop.Token);
            await stop.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.Contains("Host: ready", log(), StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            await WaitQuietlyAsync(dev);
        }
    }

    [Fact]
    public async Task A_host_that_answers_503_first_then_200_with_its_dev_run_header_is_ours()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake host and process groups are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var cli = new CliHarness();
        using var fake = FakeProject.Create(cli, node!, $"http://localhost:{FreePort()}", sendDevRun: true, statuses: [503, 200], acceptedToken: "own_token_from_config");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (dev, log) = Start(cli, stop.Token);
        try
        {
            await WaitForReadyAsync(fake, dev, log, stop.Token);
            await stop.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.Contains("Host: ready", log(), StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            await WaitQuietlyAsync(dev);
        }
    }

    [Fact]
    public async Task A_foreign_server_that_keeps_answering_200_ends_dev_with_hostNotOurs()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake host and process groups are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var cli = new CliHarness();
        using var fake = FakeProject.Create(cli, node!, $"http://localhost:{FreePort()}", sendDevRun: false, statuses: [200], acceptedToken: "own_token_from_config");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (dev, log) = Start(cli, stop.Token);
        try
        {
            var exit = await dev.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var text = log();
            Assert.Equal(5, exit);
            Assert.Contains("\"code\":\"conflict\"", text, StringComparison.Ordinal);
            Assert.Contains("\"reason\":\"hostNotOurs\"", text, StringComparison.Ordinal);
            Assert.Contains("kept answering /health/ready with 200", text, StringComparison.Ordinal);
            Assert.Contains("no Aronia-Dev-Run header", text, StringComparison.Ordinal);
            Assert.Contains("Stop it, then run aronia dev again.", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Host: ready", text, StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            await WaitQuietlyAsync(dev);
        }
    }

    private sealed class FakeProject : IDisposable
    {
        private readonly string _oldPath;
        private readonly string? _oldDotnetHostPath;

        private FakeProject(string dir, string oldPath, string? oldDotnetHostPath)
        {
            Dir = dir;
            _oldPath = oldPath;
            _oldDotnetHostPath = oldDotnetHostPath;
        }

        public string Dir { get; }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("PATH", _oldPath);
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", _oldDotnetHostPath);
        }

        public static FakeProject Create(CliHarness cli, string node, string url, bool sendDevRun, int[] statuses, string acceptedToken)
        {
            var oldPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            var oldHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            var state = Path.Combine(cli.Directory, "state");
            Directory.CreateDirectory(state);
            Directory.CreateDirectory(Path.Combine(cli.Directory, "Site.Cms"));
            Directory.CreateDirectory(Path.Combine(cli.Directory, "Model"));
            cli.Write("aronia.json", $$"""
                { "environments": { "local": { "url": "{{url}}" } }, "model": "Model", "dev": { "host": "Site.Cms", "storage": "sqlite" } }
                """);
            cli.Write("Model/aronia.schema.json", """
                { "formatVersion": 1, "hash": "sha256:test", "sites": [{ "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" }], "types": [] }
                """);
            var script = Path.Combine(cli.Directory, "fake-host.mjs");
            File.WriteAllText(script, $$"""
                import http from 'node:http';
                import fs from 'node:fs';
                const state = {{System.Text.Json.JsonSerializer.Serialize(state)}};
                const urls = process.argv.find((arg) => arg.startsWith('http://') || arg.startsWith('https://'));
                const port = Number(new URL(urls).port);
                const statuses = {{System.Text.Json.JsonSerializer.Serialize(statuses)}};
                const sendDevRun = {{(sendDevRun ? "true" : "false")}};
                const acceptedToken = {{System.Text.Json.JsonSerializer.Serialize(acceptedToken)}};
                let ready = 0;
                process.on('SIGTERM', () => process.exit(0));
                const server = http.createServer((request, response) => {
                  if (request.url.startsWith('/health/ready')) {
                    const status = statuses[Math.min(ready, statuses.length - 1)];
                    ready++;
                    const headers = {};
                    if (sendDevRun) headers['Aronia-Dev-Run'] = process.env.ARONIA_DEV_RUN ?? '';
                    response.writeHead(status, headers);
                    response.end(status === 200 ? 'Healthy' : 'Unhealthy');
                  } else if (request.url === '/api/authoring/v1/meta' && request.headers.authorization === `Bearer ${acceptedToken}`) {
                    response.writeHead(200, { 'content-type': 'application/json' });
                    response.end(JSON.stringify({ environment: 'development', actor: { id: 'local-developer' } }));
                  } else {
                    response.writeHead(401);
                    response.end();
                  }
                });
                server.listen(port, () => fs.writeFileSync(`${state}/host.pid`, String(process.pid)));
                """);
            var fakeDotnet = cli.Write("bin/dotnet", $"#!/bin/sh\nexec '{node}' '{script}' \"$@\"\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(fakeDotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            Environment.SetEnvironmentVariable("PATH", Path.Combine(cli.Directory, "bin") + Path.PathSeparator + oldPath);
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", fakeDotnet);
            return new FakeProject(cli.Directory, oldPath, oldHost);
        }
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
        var dev = AroniaCli.RunAsync(["dev", "--no-seed"], cli.Context(output, error, devHostNotOursWait: TimeSpan.FromMilliseconds(400)), token);
        return (dev, Log);
    }

    private static async Task WaitForReadyAsync(FakeProject fake, Task<int> dev, Func<string> log, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (dev.IsCompleted)
            {
                throw new InvalidOperationException($"aronia dev ended while waiting for it to be ready:\n{log()}");
            }
            if (log().Contains("Running. Press Ctrl+C", StringComparison.Ordinal))
            {
                return;
            }
            await Task.Delay(50, ct);
        }
        throw new TimeoutException($"Timed out waiting for aronia dev to be ready:\n{log()}");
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

    private static IPAddress? LanAddress()
    {
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }
            foreach (var address in network.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address.Address))
                {
                    return address.Address;
                }
            }
        }
        return null;
    }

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
