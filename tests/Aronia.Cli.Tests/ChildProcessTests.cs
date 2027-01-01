using System.Globalization;
using System.Runtime.InteropServices;

namespace Aronia.Cli.Tests;

/// <summary>
/// The real child-process runner with a small process that stops slowly: the parent waits for it, returns its exit
/// code, ignores SIGINT and passes SIGTERM on.
/// </summary>
[Collection("DevProcessPath")]
public sealed class ChildProcessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("aronia-child-process-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task SIGTERM_is_passed_to_the_child_and_its_slow_exit_code_returned()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Signals and the shell script are Unix's.");
        var ready = Path.Combine(_root, "ready");
        var script = WriteScript("TERM", ready);
        var run = ChildProcess.RunInheritedAsync(new ProcessCommand("/bin/sh", [script, ready]), CancellationToken.None);
        var pid = await WaitForPidAsync(ready);

        var started = DateTime.UtcNow;
        SendSignal(Environment.ProcessId, 15);
        var exitCode = await run.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        var elapsed = DateTime.UtcNow - started;

        Assert.Equal(7, exitCode);
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(800),
            $"Returned after {elapsed.TotalMilliseconds:0} ms, before the child's slow SIGTERM handler ended.");
        Assert.False(IsAlive(pid), "The child was still running when the parent returned.");
    }

    [Fact]
    public async Task SIGINT_to_the_parent_is_ignored_and_the_childs_slow_exit_code_returned()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Signals and the shell script are Unix's.");
        var ready = Path.Combine(_root, "ready");
        var script = WriteScript("INT", ready);
        var run = ChildProcess.RunInheritedAsync(new ProcessCommand("/bin/sh", [script, ready]), CancellationToken.None);
        var pid = await WaitForPidAsync(ready);

        SendSignal(Environment.ProcessId, 2);
        // SIGINT cancels the test's own token, so these waits use their own timeout.
#pragma warning disable xUnit1051
        await Task.Delay(300);
        Assert.False(run.IsCompleted, "SIGINT to the parent ended the wait before the child stopped.");
        Assert.True(IsAlive(pid), "SIGINT to the parent ended the child.");

        var started = DateTime.UtcNow;
        SendSignal(pid, 2);
        var exitCode = await run.WaitAsync(TimeSpan.FromSeconds(15));
#pragma warning restore xUnit1051
        var elapsed = DateTime.UtcNow - started;

        Assert.Equal(7, exitCode);
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(800),
            $"Returned after {elapsed.TotalMilliseconds:0} ms, before the child's slow SIGINT handler ended.");
        Assert.False(IsAlive(pid), "The child was still running when the parent returned.");
    }

    [Theory]
    [InlineData(130)]
    [InlineData(143)]
    public async Task An_interrupted_child_throws_a_cancellation(int exitCode)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The shell script is Unix's.");
        var command = new ProcessCommand("/bin/sh", ["-c", $"exit {exitCode}"]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ChildProcess.RunAsync(command, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(130)]
    [InlineData(143)]
    public async Task An_interrupted_inherited_child_returns_its_own_exit_code(int exitCode)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The shell script is Unix's.");
        var command = new ProcessCommand("/bin/sh", ["-c", $"exit {exitCode}"]);

        var code = await ChildProcess.RunInheritedAsync(command, TestContext.Current.CancellationToken);

        Assert.Equal(exitCode, code);
    }

    private string WriteScript(string signal, string ready)
    {
        var script = Path.Combine(_root, "slow-" + signal.ToLowerInvariant() + ".sh");
        File.WriteAllText(script, $$"""
            #!/bin/sh
            trap 'sleep 1; exit 7' {{signal}}
            echo $$ > {{ready}}
            while :; do sleep 0.1; done
            """);
        return script;
    }

    private static async Task<int> WaitForPidAsync(string path)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            try
            {
                if (File.Exists(path))
                {
                    var text = File.ReadAllText(path).Trim();
                    if (text.Length > 0 && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                    {
                        return pid;
                    }
                }
            }
            catch (IOException)
            {
            }
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the child process.");
            await Task.Delay(25);
        }
    }

    private static bool IsAlive(int pid) => KillOnUnix(pid, 0) == 0;

    private static void SendSignal(int pid, int signal) => Assert.Equal(0, KillOnUnix(pid, signal));

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillOnUnix(int pid, int signal);
}
