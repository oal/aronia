using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Aronia.Cli;
using Aronia.Cli.Commands;

namespace Aronia.Cli.Tests;

/// <summary><c>aronia dev</c> stops the processes it started: it asks them to end first and then kills what is left.</summary>
[Collection("DevProcessPath")]
public sealed class DevStopTests
{
    [Fact]
    public async Task A_child_that_ignores_SIGTERM_and_has_a_child_of_its_own_is_killed_only_after_the_grace_and_both_end()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "SIGTERM and process groups are Unix's.");
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("aronia-devstop-").FullName;
        var bystander = Process.Start(new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false })!;
        try
        {
            var parentFile = Path.Combine(dir, "parent");
            var childFile = Path.Combine(dir, "child");
            var termFile = Path.Combine(dir, "term");
            var script = """
                trap 'echo term > "$3"' TERM
                sh -c 'trap "" TERM; echo $$ > "$1"; while :; do sleep 1; done' sh "$2" &
                echo $$ > "$1"
                while :; do sleep 1; done
                """;
            using var error = new StringWriter();
            var context = new CliContext
            {
                Out = TextWriter.Null,
                Error = error,
                In = TextReader.Null,
                IsTerminal = false,
                WorkingDirectory = dir,
                GetEnvironmentVariable = _ => null,
            };
            var process = DevCommand.Start(context, "test", "/bin/sh", ["-c", script, "sh", parentFile, childFile, termFile], dir, new Dictionary<string, string>());
            var parent = await ReadPidAsync(parentFile, ct);
            var child = await ReadPidAsync(childFile, ct);
            // The ignored child makes the stop wait out the whole grace, so give the shell enough time to run its trap even
            // on a loaded machine.
            var grace = TimeSpan.FromSeconds(2);
            var stopwatch = Stopwatch.StartNew();
            await DevCommand.StopProcessesAsync([process], grace).WaitAsync(TimeSpan.FromSeconds(10), ct);
            stopwatch.Stop();
            // SIGTERM was delivered to the group before the kill (the parent wrote its trap's marker), it was not killed
            // before the grace ended, both children are gone when it returns, and a process this run didn't start is
            // untouched.
            Assert.True(stopwatch.Elapsed >= grace, $"The children were killed before the grace ended ({stopwatch.Elapsed}).");
            Assert.True(File.Exists(termFile), "The child never received SIGTERM.");
            Assert.True(process.HasExited);
            Assert.False(IsAlive(parent));
            Assert.False(IsAlive(child));
            Assert.True(IsAlive(bystander.Id));
            process.Dispose();
        }
        finally
        {
            if (!bystander.HasExited)
            {
                bystander.Kill(entireProcessTree: true);
            }
            bystander.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_child_reading_stdin_under_a_terminal_is_neither_suspended_nor_told_that_its_stdin_ended()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A pseudo-terminal and SIGTTIN are Unix's.");
        var python = FindOnPath("python3");
        var script = python is null ? FindOnPath("script") : null;
        Assert.SkipWhen(python is null && script is null, "The pseudo-terminal test needs python3 or script.");
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("aronia-devstop-pty-").FullName;
        try
        {
            var state = Path.Combine(dir, "state");
            var ended = Path.Combine(dir, "ended");
            // It reads its stdin as a watcher does; what it started says how it is a second later, and then ends it.
            const string reader = "(sleep 1; ps -o state= -p $$ > \"$1\"; kill -KILL $$) & read value; echo ended > \"$2\"";
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            var aronia = Path.Combine(AppContext.BaseDirectory, "aronia.dll");
            var command = new List<string> { "/bin/sh", "-c", "\"$@\"", "sh", dotnet, aronia, "__dev-group", "--", "/bin/sh", "-c", reader, "sh", state, ended };
            var (exit, output) = python is not null
                ? await RunProcessAsync(python, ["-c", PythonPtyScript, .. command], ct)
                : await RunProcessAsync(script!, ["-qefc", string.Join(" ", command.Select(QuoteShell)), "/dev/null"], ct);
            Assert.False(File.Exists(ended), $"The child's stdin ended at once (exit {exit}): {output}");
            Assert.True(File.Exists(state), $"The child didn't run (exit {exit}): {output}");
            Assert.StartsWith("S", (await File.ReadAllTextAsync(state, ct)).Trim(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Killing_the_parent_closes_the_wrapper_pipe_and_ends_its_children()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The pipe wrapper is Unix's.");
        var python = FindOnPath("python3");
        Assert.SkipWhen(python is null, "Holding the wrapper's stdin pipe needs python3.");
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("aronia-devstop-kill-").FullName;
        Process? parent = null;
        int? parentPid = null, childPid = null;
        try
        {
            var parentFile = Path.Combine(dir, "parent");
            var childFile = Path.Combine(dir, "child");
            var script = """
                trap '' TERM
                sh -c 'trap "" TERM; echo $$ > "$1"; while :; do sleep 1; done' sh "$2" &
                echo $$ > "$1"
                while :; do sleep 1; done
                """;
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            var aronia = Path.Combine(AppContext.BaseDirectory, "aronia.dll");
            parent = Process.Start(new ProcessStartInfo(python)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "-c",
                    PythonParentScript,
                    dotnet,
                    aronia,
                    "__dev-group",
                    "--",
                    "/bin/sh",
                    "-c",
                    script,
                    "sh",
                    parentFile,
                    childFile,
                },
            })!;
            parentPid = await ReadPidAsync(parentFile, ct);
            childPid = await ReadPidAsync(childFile, ct);
            parent.Kill();
            await parent.WaitForExitAsync(ct);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && (IsAlive(parentPid.Value) || IsAlive(childPid.Value)))
            {
                await Task.Delay(50, ct);
            }
            Assert.False(IsAlive(parentPid.Value), "The child started by aronia dev's wrapper is still running.");
            Assert.False(IsAlive(childPid.Value), "The grandchild is still running.");
        }
        finally
        {
            if (parent is not null && !parent.HasExited)
            {
                parent.Kill(entireProcessTree: true);
            }
            parent?.Dispose();
            foreach (var pid in new[] { parentPid, childPid }.OfType<int>())
            {
                if (IsAlive(pid))
                {
                    try
                    {
                        using var process = Process.GetProcessById(pid);
                        process.Kill();
                    }
                    catch (ArgumentException)
                    {
                    }
                }
            }
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_watched_input_is_not_shared_with_the_commands_dev_runs()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The test reads /proc.");
        var ct = TestContext.Current.CancellationToken;
        DevTermination.WatchesInput.Value = true;
        var (_, input) = await DevCommand.RunToEndAsync("/bin/sh", ["-c", "readlink /proc/$$/fd/0"], ct);
        Assert.NotEqual(new FileInfo("/proc/self/fd/0").LinkTarget, input.Trim());
        Assert.NotEqual("", input.Trim());
    }

    [Fact]
    public async Task Stopping_immediately_after_start_ends_the_process_within_the_bound()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "SIGTERM and process groups are Unix's.");
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("aronia-devstop-early-").FullName;
        try
        {
            using var error = new StringWriter();
            var process = DevCommand.Start(context: Context(dir, error), "test", "/bin/sh", ["-c", "while :; do sleep 1; done"], dir, new Dictionary<string, string>());
            await DevCommand.StopProcessesAsync([process], TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(6), ct);
            Assert.True(process.HasExited);
            Assert.False(IsAlive(process.Id));
            process.Dispose();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_missing_command_is_the_CLIs_not_found_problem()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The PATH lookup tested here is Unix's.");
        var dir = Directory.CreateTempSubdirectory("aronia-devstop-missing-").FullName;
        try
        {
            using var error = new StringWriter();
            var refused = Assert.Throws<CliProblemException>(() =>
                DevCommand.Start(Context(dir, error), "test", "aronia-no-such-npm-command", ["--version"], dir, new Dictionary<string, string>()));
            Assert.Equal(("not_found", "commandNotFound"), (refused.Problem.Code, refused.Problem.Reason));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Ctrl_c_during_npm_install_stops_the_install()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake npm script is a Unix shell script.");
        var ct = TestContext.Current.CancellationToken;
        var npm = FindOnPath("npm");
        Assert.SkipWhen(npm is null, "The test needs npm on the PATH to put a fake npm beside it.");
        using var cli = new CliHarness();
        var oldPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        var fakeBin = Path.Combine(cli.Directory, "bin");
        Directory.CreateDirectory(fakeBin);
        var npmPid = Path.Combine(cli.Directory, "npm.pid");
        var fakeNpm = cli.Write("bin/npm", $"#!/bin/sh\necho $$ > '{npmPid}'\ntrap '' TERM INT\nwhile :; do sleep 1; done\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(fakeNpm, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var port = FreePort();
        cli.Write("aronia.json", $$"""
            { "environments": { "local": { "url": "http://localhost:{{port}}" } }, "model": "Model", "dev": { "host": "Site.Cms", "web": "web", "storage": "sqlite" } }
            """);
        cli.Write("global.json", File.ReadAllText(Repo.PathOf("global.json")));
        cli.Write("Model/aronia.schema.json", Manifest("main"));
        cli.Write("web/package.json", """{ "name": "web", "private": true, "scripts": { "dev": "sleep 30" } }""");
        cli.Write("Site.Cms/Site.Cms.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        cli.Write("Site.Cms/Program.cs", """
            using System.Net;
            var listener = new HttpListener();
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
        Environment.SetEnvironmentVariable("PATH", fakeBin + Path.PathSeparator + oldPath);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var error = new StringWriter();
        Task<int>? dev = null;
        try
        {
            dev = AroniaCli.RunAsync(["dev", "--no-seed"], cli.Context(TextWriter.Null, error), stop.Token);
            int installPid;
            try
            {
                installPid = await ReadPidAsync(npmPid, ct, attempts: 2000);
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidOperationException($"{exception.Message}\n{error}", exception);
            }
            await stop.CancelAsync();
            Assert.Equal(0, await dev.WaitAsync(TimeSpan.FromSeconds(30), ct));
            Assert.False(IsAlive(installPid), "npm install was still running after aronia dev stopped.");
        }
        finally
        {
            await stop.CancelAsync();
            if (dev is not null)
            {
                try
                {
                    await dev.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
                }
                catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
                {
                    // The assertion already failed; don't leave the in-process command writing to a disposed writer.
                }
            }
            Environment.SetEnvironmentVariable("PATH", oldPath);
        }
    }

    private const string PythonPtyScript = """
        import os, pty, sys
        pid, fd = pty.fork()
        if pid == 0:
            os.execvp(sys.argv[1], sys.argv[1:])
        out = []
        while True:
            try:
                data = os.read(fd, 4096)
            except OSError:
                break
            if not data:
                break
            out.append(data)
        _, status = os.waitpid(pid, 0)
        sys.stdout.buffer.write(b"".join(out))
        if os.WIFEXITED(status):
            sys.exit(os.WEXITSTATUS(status))
        sys.exit(128 + os.WTERMSIG(status))
        """;

    private const string PythonParentScript = """
        import subprocess, sys, time
        p = subprocess.Popen(sys.argv[1:], stdin=subprocess.PIPE)
        while True:
            time.sleep(1)
        """;

    private static CliContext Context(string dir, TextWriter error) => new()
    {
        Out = TextWriter.Null,
        Error = error,
        In = TextReader.Null,
        IsTerminal = false,
        WorkingDirectory = dir,
        GetEnvironmentVariable = _ => null,
    };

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

    private static string QuoteShell(string argument) => "'" + argument.Replace("'", "'\''", StringComparison.Ordinal) + "'";

    private static async Task<(int Exit, string Output)> RunProcessAsync(string file, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("The process didn't end in time (it was probably stopped on its terminal input).");
        }
        return (process.ExitCode, await stdout + await stderr);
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

    private static async Task<int> ReadPidAsync(string path, CancellationToken ct, int attempts = 200)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (File.Exists(path) && int.TryParse((await File.ReadAllTextAsync(path, ct)).Trim(), out var pid))
            {
                return pid;
            }
            await Task.Delay(25, ct);
        }
        throw new InvalidOperationException($"No pid was written to {path}.");
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
