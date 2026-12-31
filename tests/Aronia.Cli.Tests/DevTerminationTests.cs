using Aronia.Cli.Commands;
using Aronia.Cli.Output;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Aronia.Cli.Tests;

/// <summary>
/// <c>aronia dev</c> keeps running while its cleanup does, including a slow container stop; a second Ctrl+C ends it at
/// once, SIGTERM starts the same cleanup, and the project lock stays held until the cleanup ends.
/// </summary>
[Collection("DevProcessPath")]
public sealed class DevTerminationTests
{
    [Fact]
    public async Task Ctrl_c_waits_for_a_slow_container_stop_and_holds_the_dev_lock_until_it_ends()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "SIGINT and the fake shell scripts are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var fake = new FakeDev(node);
        using var dev = fake.Start();
        try
        {
            await dev.WaitForAsync("Running. Press Ctrl+C to stop.", TestContext.Current.CancellationToken);
            SendSignal(dev.Process.Id, 2);

            await dev.WaitForFileAsync(fake.StopStarted, TestContext.Current.CancellationToken);
            // 2 seconds pass: the note appears, but the process must still be waiting for the stop to finish.
            await dev.WaitForAsync("still stopping", TestContext.Current.CancellationToken);
            Assert.Contains("Press Ctrl+C again", dev.Log, StringComparison.Ordinal);
            Assert.Contains("stop at once", dev.Log, StringComparison.Ordinal);
            Assert.False(dev.Process.HasExited, $"aronia dev exited before its cleanup ended:\n{dev.Log}");
            Assert.False(File.Exists(fake.StopFinished), "The fake container stop finished before the gate was released.");

            // A new aronia dev in this gap is refused by the project lock with its clear message.
            using var second = fake.Start();
            await second.Process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(5, second.Process.ExitCode);
            Assert.Contains("\"reason\":\"devAlreadyRunning\"", second.Log, StringComparison.Ordinal);
            Assert.Contains("already running for this project", second.Log, StringComparison.Ordinal);
            Assert.Contains("Stop the other", second.Log, StringComparison.Ordinal);
            Assert.False(dev.Process.HasExited, $"aronia dev exited while its cleanup was still waiting:\n{dev.Log}");

            await File.WriteAllTextAsync(fake.Gate, "go", TestContext.Current.CancellationToken);
            await dev.Process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(0, dev.Process.ExitCode);
            Assert.True(File.Exists(fake.StopFinished), "The container stop did not finish.");
            Assert.Contains("\"stopped\":true", dev.Log, StringComparison.Ordinal);
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task A_second_Ctrl_c_ends_a_slow_stop_at_once()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "SIGINT and the fake shell scripts are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var fake = new FakeDev(node);
        using var dev = fake.Start();
        try
        {
            await dev.WaitForAsync("Running. Press Ctrl+C to stop.", TestContext.Current.CancellationToken);
            SendSignal(dev.Process.Id, 2);
            await dev.WaitForFileAsync(fake.StopStarted, TestContext.Current.CancellationToken);
            // The same Ctrl+C passed on again (npm run does) is not a second one.
            SendSignal(dev.Process.Id, 2);
            await dev.WaitForAsync("still stopping", TestContext.Current.CancellationToken);
            Assert.False(dev.Process.HasExited, $"A repeat of the first signal ended aronia dev:\n{dev.Log}");

            SendSignal(dev.Process.Id, 2);
            await dev.Process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(130, dev.Process.ExitCode);
            Assert.False(File.Exists(fake.StopFinished), "The second Ctrl+C waited for the container stop.");
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task A_quick_second_Ctrl_c_in_a_terminal_does_not_cut_the_container_stop_short()
    {
        using var fake = TerminalFake(out var setsid);
        using var dev = fake.Start(setsid);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync("Running. Press Ctrl+C to stop.", ct);
            SendSignalToGroup(dev.Process.Id, 2);
            await dev.WaitForFileAsync(fake.StopStarted, ct);
            SendSignalToGroup(dev.Process.Id, 2);

            await dev.WaitForAsync("still stopping", ct);
            Assert.False(dev.Process.HasExited, $"aronia dev exited before its cleanup ended:\n{dev.Log}");
            Assert.NotEqual(dev.Process.Id, GroupOf(fake.StopProcessId));

            await File.WriteAllTextAsync(fake.Gate, "go", ct);
            await dev.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
            Assert.Equal(0, dev.Process.ExitCode);
            Assert.True(File.Exists(fake.StopFinished), $"The container stop did not finish:\n{dev.Log}");
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task A_later_second_Ctrl_c_in_a_terminal_ends_the_stop_with_dev_and_claims_nothing()
    {
        using var fake = TerminalFake(out var setsid);
        using var dev = fake.Start(setsid);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync("Running. Press Ctrl+C to stop.", ct);
            SendSignalToGroup(dev.Process.Id, 2);
            await dev.WaitForFileAsync(fake.StopStarted, ct);
            await dev.WaitForAsync("still stopping", ct);
            var stop = fake.StopProcessId;
            Assert.NotEqual(dev.Process.Id, GroupOf(stop));

            SendSignalToGroup(dev.Process.Id, 2);
            await dev.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(130, dev.Process.ExitCode);
            Assert.DoesNotContain("Stopped (", dev.Log, StringComparison.Ordinal);
            await EndsAsync(stop, "The container stop", ct);
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task A_stop_that_fails_is_not_reported_as_stopped()
    {
        using var fake = TerminalFake(out var setsid);
        File.WriteAllText(fake.StopFails, "");
        using var dev = fake.Start(setsid);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync("Running. Press Ctrl+C to stop.", ct);
            SendSignalToGroup(dev.Process.Id, 2);
            await dev.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.Equal(1, dev.Process.ExitCode);
            Assert.Contains("may still be running: the runtime is broken", dev.Log, StringComparison.Ordinal);
            Assert.Contains("stop aronia-dev-project", dev.Log, StringComparison.Ordinal);
            Assert.DoesNotContain("Stopped (", dev.Log, StringComparison.Ordinal);
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    /// <summary>Podman says <c>stopping</c> after a stop that ended halfway, with the container's process still there.</summary>
    [Theory]
    [InlineData("running")]
    [InlineData("stopping")]
    public async Task A_stop_a_signal_ended_is_run_again(string status)
    {
        using var fake = TerminalFake(out var setsid);
        File.WriteAllText(fake.StopFails, "once");
        File.WriteAllText(fake.Status, status);
        File.WriteAllText(fake.Gate, "go");
        using var dev = fake.Start(setsid);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync("Running. Press Ctrl+C to stop.", ct);
            SendSignalToGroup(dev.Process.Id, 2);
            await dev.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.Equal(0, dev.Process.ExitCode);
            Assert.True(File.Exists(fake.StopFinished), $"The container stop did not finish:\n{dev.Log}");
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task Ctrl_c_before_the_container_is_taken_over_leaves_it_and_claims_nothing()
    {
        using var fake = TerminalFake(out var setsid);
        File.WriteAllText(fake.SetupHangs, "");
        using var dev = fake.Start(setsid);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync("Postgres: container", ct);
            SendSignalToGroup(dev.Process.Id, 2);
            await dev.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.Equal(0, dev.Process.ExitCode);
            Assert.Contains("the container aronia-dev-project is as it was", dev.Log, StringComparison.Ordinal);
            Assert.DoesNotContain("Stopped (", dev.Log, StringComparison.Ordinal);
            Assert.DoesNotContain("\"stopped\":true", dev.Log.Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.False(File.Exists(fake.StopStarted), $"The container was stopped:\n{dev.Log}");
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task A_start_the_runtime_ends_just_before_the_cancellation_is_not_a_failed_start()
    {
        using var fake = TerminalFake(out _);
        File.WriteAllText(fake.StartFails, "");
        var ct = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var start = DevCommand.StartPostgresAsync(fake.Runtime, "aronia-dev-project", fake.PgPort, hostNetwork: true, create: false, cancel.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (!File.Exists(fake.StartRan) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, ct);
            }
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        }
        finally
        {
            await fake.CloseAsync();
        }
    }

    private static FakeDev TerminalFake(out string setsid)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Process groups and the fake shell scripts are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        var found = FindOnPath("setsid");
        Assert.SkipWhen(found is null, "Signalling a group of the test's own needs setsid.");
        setsid = found;
        return new FakeDev(node);
    }

    private static void SendSignalToGroup(int leader, int signal) => Assert.Equal(0, KillOnUnix(-leader, signal));

    private static async Task EndsAsync(int pid, string what, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (IsAlive(pid))
        {
            Assert.True(DateTime.UtcNow < deadline, $"{what} is still running.");
            await Task.Delay(25, ct);
        }
    }

    [DllImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static extern int GroupOf(int pid);

    [Fact]
    public async Task Cancelling_at_the_reset_prompt_ends_the_command_though_the_read_never_returns()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cli = new CliHarness();
        cli.Write("aronia.json", """
            { "environments": { "local": { "url": "http://127.0.0.1:1" } }, "model": "Model", "dev": { "host": "Site.Cms", "storage": "sqlite" } }
            """);
        cli.Write("Site.Cms/appsettings.json", "{}");
        using var input = new BlockingReader();
        using var error = new StringWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var context = cli.Context(TextWriter.Null, error, terminal: true, input: input);
        var run = Task.Run(() => AroniaCli.RunAsync(["dev", "--reset", "--text"], context, stop.Token), ct);
        await input.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

        await stop.CancelAsync();
        Assert.Equal(ExitCodes.Cancelled, await run.WaitAsync(TimeSpan.FromSeconds(15), ct));
    }

    /// <summary>A terminal nobody types at.</summary>
    private sealed class BlockingReader : TextReader
    {
        private readonly ManualResetEventSlim _closed = new();

        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override string? ReadLine()
        {
            Asked.TrySetResult();
            _closed.Wait();
            return null;
        }

        protected override void Dispose(bool disposing)
        {
            _closed.Set();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task SIGTERM_starts_cleanup_and_waits_for_it_too()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "SIGTERM and the fake shell scripts are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        using var fake = new FakeDev(node);
        using var dev = fake.Start();
        try
        {
            await dev.WaitForAsync("Running. Press Ctrl+C to stop.", TestContext.Current.CancellationToken);
            SendSignal(dev.Process.Id, 15);
            await dev.WaitForFileAsync(fake.StopStarted, TestContext.Current.CancellationToken);
            await dev.WaitForAsync("still stopping", TestContext.Current.CancellationToken);
            Assert.False(dev.Process.HasExited, $"aronia dev exited on SIGTERM before its cleanup ended:\n{dev.Log}");
            Assert.False(File.Exists(fake.StopFinished), "The fake container stop finished before the gate was released.");

            await File.WriteAllTextAsync(fake.Gate, "go", TestContext.Current.CancellationToken);
            await dev.Process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(0, dev.Process.ExitCode);
            Assert.True(File.Exists(fake.StopFinished), "The container stop did not finish.");
            Assert.Contains("\"stopped\":true", dev.Log, StringComparison.Ordinal);
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    /// <summary>Programs that start dev read these lines, so a change to them breaks those programs.</summary>
    [Fact]
    public async Task The_lines_that_programs_read_keep_their_text_and_have_no_label()
    {
        Assert.Equal("Host: ready", DevCommand.HostReadyLine);
        Assert.StartsWith("Running.", DevCommand.RunningLine, StringComparison.Ordinal);
        using var fake = UnixFake();
        File.WriteAllText(fake.Gate, "go");
        using var dev = fake.Start(stopOnStdinEnd: true);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync(DevCommand.RunningLine, ct);
            var lines = dev.Log.Split(Environment.NewLine);
            Assert.Contains(DevCommand.HostReadyLine, lines);
            Assert.Contains(DevCommand.RunningLine, lines);
        }
        finally
        {
            dev.Process.StandardInput.Close();
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task The_end_of_the_input_stops_a_running_dev_and_what_arrives_before_it_does_not()
    {
        using var fake = UnixFake();
        File.WriteAllText(fake.Gate, "go");
        using var dev = fake.Start(stopOnStdinEnd: true);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync(DevCommand.RunningLine, ct);
            await dev.Process.StandardInput.WriteAsync("stop\n\n\u0003\u0004".AsMemory(), ct);
            await dev.Process.StandardInput.FlushAsync(ct);
            await Task.Delay(500, ct);
            Assert.False(dev.Process.HasExited, $"What arrived on the input stopped aronia dev:\n{dev.Log}");
            Assert.False(File.Exists(fake.StopStarted), $"What arrived on the input stopped the container:\n{dev.Log}");

            dev.Process.StandardInput.Close();
            await AssertStoppedAsync(fake, dev, ct);
            await EndsAsync(fake.HostProcessId, "The host", ct);
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task The_end_of_the_input_during_the_containers_start_ends_the_start_and_stops_the_container()
    {
        using var fake = UnixFake();
        File.WriteAllText(fake.Gate, "go");
        File.WriteAllText(fake.Status, "stopping");
        File.WriteAllText(fake.StartHangs, "");
        using var dev = fake.Start(stopOnStdinEnd: true);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForFileAsync(fake.StartRan, ct);
            dev.Process.StandardInput.Close();
            await AssertStoppedAsync(fake, dev, ct);
            // The runtime may be a script around the real one, as the fake is. Left running, it could start the container again after the stop.
            Assert.False(IsAlive(fake.StartProcessId), "The container's start outlived aronia dev.");
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task The_end_of_the_input_during_the_first_build_stops_everything()
    {
        using var fake = UnixFake();
        File.WriteAllText(fake.Gate, "go");
        File.WriteAllText(fake.HostBuilds, "");
        using var dev = fake.Start(stopOnStdinEnd: true);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForFileAsync(fake.HostPid, ct);
            dev.Process.StandardInput.Close();
            await AssertStoppedAsync(fake, dev, ct);
            Assert.DoesNotContain(DevCommand.HostReadyLine, dev.Log, StringComparison.Ordinal);
            await EndsAsync(fake.HostProcessId, "The host", ct);
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    /// <summary>The program that started dev held its input and both outputs, so the cleanup also writes to broken pipes.</summary>
    [Fact]
    public async Task Killing_the_program_that_started_dev_stops_everything()
    {
        using var fake = UnixFake();
        using var parent = fake.StartByParent();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await parent.WaitForAsync(DevCommand.RunningLine, ct);
            var dev = fake.DevProcessId;
            parent.Process.Kill();
            await parent.Process.WaitForExitAsync(ct);

            // Past two seconds, so the note that dev is still stopping is written to the broken pipe as well.
            await WaitForFileAsync(fake.StopStarted, ct);
            await Task.Delay(DevTermination.StillStoppingAfter + TimeSpan.FromMilliseconds(500), ct);
            Assert.True(IsAlive(dev), "aronia dev ended before its cleanup did.");
            await File.WriteAllTextAsync(fake.Gate, "go", ct);

            await EndsAsync(dev, "aronia dev", ct);
            await EndsAsync(fake.HostProcessId, "The host", ct);
            Assert.True(File.Exists(fake.StopFinished), "The container stop did not finish.");
            AssertLockIsFree(fake);
        }
        finally
        {
            await fake.CloseAsync(parent);
        }
    }

    [Fact]
    public async Task One_signal_after_the_end_of_the_input_ends_a_slow_stop_at_once()
    {
        using var fake = UnixFake();
        using var dev = fake.Start(stopOnStdinEnd: true);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync(DevCommand.RunningLine, ct);
            dev.Process.StandardInput.Close();
            await dev.WaitForFileAsync(fake.StopStarted, ct);
            await dev.WaitForAsync("still stopping", ct);

            SendSignal(dev.Process.Id, 15);
            await dev.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(DevTermination.SigTermExitCode, dev.Process.ExitCode);
            Assert.False(File.Exists(fake.StopFinished), "The signal waited for the container stop.");
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task The_end_of_the_input_after_a_signal_is_not_a_second_request()
    {
        using var fake = UnixFake();
        using var dev = fake.Start(stopOnStdinEnd: true);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync(DevCommand.RunningLine, ct);
            SendSignal(dev.Process.Id, 15);
            await dev.WaitForFileAsync(fake.StopStarted, ct);
            await dev.WaitForAsync("still stopping", ct);
            dev.Process.StandardInput.Close();
            await Task.Delay(500, ct);
            Assert.False(dev.Process.HasExited, $"The end of the input cut the cleanup short:\n{dev.Log}");

            await File.WriteAllTextAsync(fake.Gate, "go", ct);
            await AssertStoppedAsync(fake, dev, ct);
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task Without_the_option_an_input_that_has_ended_changes_nothing()
    {
        using var fake = UnixFake();
        File.WriteAllText(fake.Gate, "go");
        using var dev = fake.Start(endedInput: true);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await dev.WaitForAsync(DevCommand.RunningLine, ct);
            await Task.Delay(500, ct);
            Assert.False(dev.Process.HasExited, $"The end of the input stopped aronia dev:\n{dev.Log}");
            Assert.False(File.Exists(fake.StopStarted), $"The end of the input stopped the container:\n{dev.Log}");

            SendSignal(dev.Process.Id, 15);
            await AssertStoppedAsync(fake, dev, ct);
        }
        finally
        {
            await fake.CloseAsync(dev);
        }
    }

    [Fact]
    public async Task A_reset_asks_nothing_when_the_input_is_watched_for_its_end()
    {
        using var cli = new CliHarness();
        using var error = new StringWriter();
        using var input = new StringReader("y\n");
        var context = cli.Context(TextWriter.Null, error, terminal: true, input: input);
        DevTermination.WatchesInput.Value = true;
        var facts = new ResetFacts("sqlite", "site.db", "sqlite:site.db", "test", null, 1, null);
        var refused = await Assert.ThrowsAsync<CliProblemException>(() => DevReset.AuthorizeAsync(context, new CliOutput(context, OutputFormat.Text),
            CliOutput.Log(context), facts, dryRun: false, confirm: null, TestContext.Current.CancellationToken));
        Assert.Equal("confirmTokenRequired", refused.Problem.Reason);
        Assert.DoesNotContain("[y/N]", error.ToString(), StringComparison.Ordinal);
    }

    private static FakeDev UnixFake()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake shell scripts are Unix's.");
        var node = FindOnPath("node");
        Assert.SkipWhen(node is null, "The fake host runs on node.");
        return new FakeDev(node);
    }

    private static async Task AssertStoppedAsync(FakeDev fake, DevProcess dev, CancellationToken ct)
    {
        await dev.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.True(dev.Process.ExitCode == 0, $"Exit code {dev.Process.ExitCode}:\n{dev.Log}");
        Assert.Contains("\"stopped\":true", dev.Log, StringComparison.Ordinal);
        Assert.True(File.Exists(fake.StopFinished), $"The container stop did not finish:\n{dev.Log}");
        AssertLockIsFree(fake);
    }

    private static void AssertLockIsFree(FakeDev fake)
    {
        using var cli = new CliHarness();
        using var projectLock = DevProjectLock.Acquire(fake.Project, fake.LockDir, CliOutput.Log(cli.Context(TextWriter.Null, TextWriter.Null)));
        Assert.NotNull(projectLock);
    }

    /// <summary>Signal 0 asks whether the process is there.</summary>
    private static bool IsAlive(int pid) => KillOnUnix(pid, 0) == 0;

    private static async Task WaitForFileAsync(string path, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!File.Exists(path))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {Path.GetFileName(path)}.");
            await Task.Delay(25, ct);
        }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillOnUnix(int pid, int signal);

    private static void SendSignal(int pid, int signal)
    {
        Assert.Equal(0, KillOnUnix(pid, signal));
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

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static void SetExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class FakeDev : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("aronia-dev-termination-").FullName;
        private readonly string _node;
        private readonly string _stopPid;
        private readonly string _startPid;
        private readonly string _devPid;

        public FakeDev(string node)
        {
            _node = node;
            Project = Path.Combine(_root, "project");
            Config = Path.Combine(_root, "config");
            Home = Path.Combine(_root, "home");
            LockDir = Path.Combine(_root, "locks");
            Bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(Path.Combine(Project, "Model"));
            Directory.CreateDirectory(Path.Combine(Project, "Site.Cms"));
            Directory.CreateDirectory(Bin);
            Directory.CreateDirectory(Home);
            HostPort = FreePort();
            PgPort = FreePort();
            Gate = Path.Combine(_root, "gate");
            StopStarted = Path.Combine(_root, "stop-started");
            StopFinished = Path.Combine(_root, "stop-finished");
            StopFails = Path.Combine(_root, "stop-fails");
            StartFails = Path.Combine(_root, "start-fails");
            SetupHangs = Path.Combine(_root, "setup-hangs");
            Status = Path.Combine(_root, "status");
            StartRan = Path.Combine(_root, "start-ran");
            StartHangs = Path.Combine(_root, "start-hangs");
            HostBuilds = Path.Combine(_root, "host-builds");
            HostPid = Path.Combine(_root, "host.pid");
            _startPid = Path.Combine(_root, "start.pid");
            _devPid = Path.Combine(_root, "dev.pid");
            _stopPid = Path.Combine(_root, "stop.pid");

            File.WriteAllText(Path.Combine(Project, "aronia.json"), $$"""
                { "environments": { "local": { "url": "http://127.0.0.1:{{HostPort}}" } }, "model": "Model", "dev": { "host": "Site.Cms" } }
                """);
            File.WriteAllText(Path.Combine(Project, "Model", "aronia.schema.json"), """
                { "formatVersion": 1, "hash": "sha256:test", "sites": [{ "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" }], "types": [] }
                """);

            var hostScript = Path.Combine(_root, "fake-host.mjs");
            File.WriteAllText(hostScript, $$"""
                import http from 'node:http';
                import fs from 'node:fs';
                fs.writeFileSync({{JsonSerializer.Serialize(HostPid)}}, String(process.pid));
                const urls = process.argv.find((arg) => arg.startsWith('http://'));
                const port = Number(new URL(urls).port);
                const devRun = process.env.ARONIA_DEV_RUN;
                const server = http.createServer((request, response) => {
                  if (request.url === '/health/ready') {
                    response.writeHead(200, devRun ? { 'Aronia-Dev-Run': devRun } : {});
                    response.end('ok');
                  } else {
                    response.writeHead(404);
                    response.end();
                  }
                });
                if (fs.existsSync({{JsonSerializer.Serialize(HostBuilds)}})) setInterval(() => {}, 1000);
                else server.listen(port, '127.0.0.1');
                process.on('SIGTERM', () => process.exit(0));
                """);
            var fakeDotnet = Path.Combine(Bin, "dotnet");
            File.WriteAllText(fakeDotnet, $"#!/bin/sh\nexec {Quote(node)} {Quote(hostScript)} \"$@\"\n");
            SetExecutable(fakeDotnet);

            Runtime = Path.Combine(_root, "runtime.sh");
            File.WriteAllText(Runtime, $$"""
                #!/bin/sh
                case " $* " in
                  *" stop "*)
                    if [ -f {{Quote(StopFails)}} ]; then
                      if grep -q once {{Quote(StopFails)}}; then rm {{Quote(StopFails)}}; exit 130; fi
                      echo 'the runtime is broken' >&2; exit 125
                    fi
                    echo $$ > {{Quote(_stopPid)}}
                    : > {{Quote(StopStarted)}}
                    while [ ! -f {{Quote(Gate)}} ]; do sleep 0.05; done
                    : > {{Quote(StopFinished)}}
                    exit 0
                    ;;
                esac
                case " $* " in
                  *" start "*)
                    if [ -f {{Quote(StartFails)}} ]; then : > {{Quote(StartRan)}}; echo 'interrupted' >&2; exit 1; fi
                    if [ -f {{Quote(StartHangs)}} ]; then sleep 60 & echo $! > {{Quote(_startPid)}}; : > {{Quote(StartRan)}}; wait; fi
                    ;;
                esac
                case " $* " in
                  *" container inspect "*)
                    if [ -f {{Quote(SetupHangs)}} ]; then exec sleep 20; fi
                    case "$*" in
                      *"State.Running"*) if grep -qs stopping {{Quote(Status)}}; then echo false; else echo true; fi; exit 0;;
                      *"State.Status"*) if [ -f {{Quote(Status)}} ]; then cat {{Quote(Status)}}; else echo running; fi; exit 0;;
                      *) echo 'host null ["-c","port={{PgPort.ToString(CultureInfo.InvariantCulture)}}","-c","listen_addresses=127.0.0.1"]'; exit 0;;
                    esac
                    ;;
                esac
                case " $* " in
                  *" exec "*)
                    case "$*" in
                      *"psql"*) echo listening; exit 0;;
                      *) exit 0;;
                    esac
                    ;;
                esac
                exit 0
                """);
            SetExecutable(Runtime);
        }

        public string Project { get; }
        public string Config { get; }
        public string Home { get; }
        public string LockDir { get; }
        public string Bin { get; }
        public string Runtime { get; }
        public int HostPort { get; }
        public int PgPort { get; }
        public string Gate { get; }
        public string StopStarted { get; }
        public string StopFinished { get; }
        public string StopFails { get; }
        public string StartFails { get; }
        public string SetupHangs { get; }
        public string Status { get; }
        public string StartRan { get; }
        public string StartHangs { get; }
        public string HostBuilds { get; }
        public string HostPid { get; }

        public int StopProcessId => ReadPid(_stopPid);
        public int StartProcessId => ReadPid(_startPid);
        public int HostProcessId => ReadPid(HostPid);
        public int DevProcessId => ReadPid(_devPid);

        private static int ReadPid(string file) => int.Parse(File.ReadAllText(file).Trim(), CultureInfo.InvariantCulture);

        /// <param name="ownGroup">In a process group of its own (<c>setsid</c>), so a test can signal the group as a terminal does.</param>
        /// <param name="stopOnStdinEnd">With <c>--stop-on-stdin-end</c>, and an input that the test holds.</param>
        /// <param name="endedInput">With an input that has ended.</param>
        public DevProcess Start(string? ownGroup = null, bool stopOnStdinEnd = false, bool endedInput = false)
        {
            var info = StartInfo(ownGroup is null ? [] : [ownGroup], stopOnStdinEnd);
            info.RedirectStandardInput = stopOnStdinEnd || endedInput;
            var process = Process.Start(info)!;
            if (endedInput)
            {
                process.StandardInput.Close();
            }
            return new DevProcess(process);
        }

        /// <summary>Starts dev with <c>--stop-on-stdin-end</c> from another program, which holds its input and outputs. The result is that program.</summary>
        public DevProcess StartByParent()
        {
            const string parent = """
                const [pidFile, file, ...args] = process.argv.slice(1);
                const dev = require('node:child_process').spawn(file, args, { stdio: 'pipe' });
                require('node:fs').writeFileSync(pidFile, String(dev.pid));
                dev.stdout.pipe(process.stdout);
                dev.stderr.pipe(process.stderr);
                """;
            return new DevProcess(Process.Start(StartInfo([_node, "-e", parent, _devPid], stopOnStdinEnd: true))!);
        }

        private ProcessStartInfo StartInfo(IReadOnlyList<string> runner, bool stopOnStdinEnd)
        {
            // The CLI's own apphost, not `dotnet aronia.dll`: a process started by the dotnet host finds `dotnet` in its own
            // folder before PATH, and would run the real one instead of the fake.
            var cli = Path.Combine(AppContext.BaseDirectory, "aronia");
            List<string> command = [.. runner, cli, "dev", "--no-web", "--no-seed", "--pg-port", PgPort.ToString(CultureInfo.InvariantCulture)];
            if (stopOnStdinEnd)
            {
                command.Add("--stop-on-stdin-end");
            }
            var info = new ProcessStartInfo(command[0])
            {
                WorkingDirectory = Project,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in command.Skip(1))
            {
                info.ArgumentList.Add(argument);
            }
            foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("ARONIA_", StringComparison.Ordinal)).ToList())
            {
                info.Environment.Remove(key);
            }
            info.Environment["PATH"] = Bin + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "");
            info.Environment["ARONIA_CONTAINER_CLI"] = Runtime;
            info.Environment["ARONIA_DEV_LOCK_DIR"] = LockDir;
            info.Environment["ARONIA_CONFIG_DIR"] = Config;
            info.Environment["HOME"] = Home;
            info.Environment["ARONIA_DEV_HOST_NETWORK"] = "1";
            info.Environment["ARONIA_AGENT"] = "0";
            return info;
        }

        /// <summary>Lets a waiting fake stop finish, and ends anything the test left running.</summary>
        public async Task CloseAsync(DevProcess? dev = null)
        {
            try
            {
                await File.WriteAllTextAsync(Gate, "go");
            }
            catch (IOException)
            {
            }
            if (dev is not null && !dev.Process.HasExited)
            {
                try
                {
                    await dev.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    dev.Process.Kill(entireProcessTree: true);
                    await dev.Process.WaitForExitAsync();
                }
            }
            foreach (var pidFile in new[] { _devPid, HostPid, _stopPid, _startPid })
            {
                try
                {
                    if (int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
                    {
                        using var process = Process.GetProcessById(pid);
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or ArgumentException or TimeoutException)
                {
                }
            }
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class DevProcess : IDisposable
    {
        private readonly StringBuilder _log = new();
        private readonly object _gate = new();

        public DevProcess(Process process)
        {
            Process = process;
            process.OutputDataReceived += (_, e) => Append(e.Data);
            process.ErrorDataReceived += (_, e) => Append(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        public Process Process { get; }

        public string Log
        {
            get
            {
                lock (_gate)
                {
                    return _log.ToString();
                }
            }
        }

        private void Append(string? line)
        {
            if (line is null)
            {
                return;
            }
            lock (_gate)
            {
                _log.AppendLine(line);
            }
        }

        public async Task WaitForAsync(string text, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!Log.Contains(text, StringComparison.Ordinal))
            {
                if (Process.HasExited)
                {
                    throw new InvalidOperationException($"The process exited before '{text}':\n{Log}");
                }
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"Timed out waiting for '{text}':\n{Log}");
                }
                await Task.Delay(25, ct);
            }
        }

        public async Task WaitForFileAsync(string path, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!File.Exists(path))
            {
                if (Process.HasExited)
                {
                    throw new InvalidOperationException($"The process exited before {Path.GetFileName(path)} appeared:\n{Log}");
                }
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"Timed out waiting for {Path.GetFileName(path)}:\n{Log}");
                }
                await Task.Delay(25, ct);
            }
        }

        public void Dispose()
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
            }
            Process.Dispose();
        }
    }
}
