using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Aronia.Cli;

/// <summary>A child process to run: an executable and an argument list (never a shell string), and the folder it runs in.</summary>
internal sealed record ProcessCommand(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null);

/// <summary>What a child process that ran to its end wrote and its exit code. <see cref="ChildProcess.NotFound"/> means it couldn't be started.</summary>
internal sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    /// <summary>Standard output, then standard error, without a blank line between them.</summary>
    public string Output
    {
        get
        {
            var output = StandardOutput.TrimEnd('\r', '\n');
            var error = StandardError.TrimEnd('\r', '\n');
            return output.Length == 0 ? error : error.Length == 0 ? output : output + "\n" + error;
        }
    }
}

/// <summary>The default runner for child processes: argument lists only, no shell.</summary>
internal static partial class ChildProcess
{
    /// <summary>The exit code when the executable couldn't be started (as a shell reports a missing command).</summary>
    public const int NotFound = 127;

    /// <summary>The exit codes a child has when it is interrupted by SIGINT or SIGTERM.</summary>
    private const int InterruptedBySigInt = 130;
    private const int InterruptedBySigTerm = 143;

    /// <summary>STATUS_CONTROL_C_EXIT, how Windows ends a process on Ctrl+C.</summary>
    private const int InterruptedOnWindows = unchecked((int)0xC000013A);

    private const int SigTerm = 15;

    /// <summary>Whether a child's exit code means it was interrupted by a signal rather than finished or failed.</summary>
    public static bool IsInterrupted(int exitCode) => exitCode is InterruptedBySigInt or InterruptedBySigTerm or InterruptedOnWindows;

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int KillUnix(int pid, int signal);

    public static async Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(command.FileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (command.WorkingDirectory is not null)
        {
            info.WorkingDirectory = command.WorkingDirectory;
        }
        foreach (var argument in command.Arguments)
        {
            info.ArgumentList.Add(argument);
        }
        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (Win32Exception e)
        {
            return new ProcessResult(NotFound, "", e.Message);
        }
        if (process is null)
        {
            return new ProcessResult(NotFound, "", $"Couldn't start {command.FileName}.");
        }
        using (process)
        {
            // Nothing to answer: a command that reads its input gets an end instead of waiting.
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It already ended.
            }
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // It exited meanwhile.
                }
                throw;
            }
            var exitCode = process.ExitCode;
            var standardOutput = await stdout.ConfigureAwait(false);
            var standardError = await stderr.ConfigureAwait(false);
            if (IsInterrupted(exitCode))
            {
                // The terminal sends the signal to the child too, so the child can be gone before this process's
                // token is canceled: a signal exit is a cancellation either way.
                throw new OperationCanceledException($"The command was interrupted (exit code {exitCode}).", cancellationToken);
            }
            return new ProcessResult(exitCode, standardOutput, standardError);
        }
    }

    /// <summary>
    /// Runs a long-running child with this process's own streams, so it owns the terminal: it asks its questions and
    /// handles Ctrl+C itself. The parent ignores SIGINT and passes SIGTERM on to the child, waits for it to stop and
    /// returns the child's exit code, so the shell never returns while the child is still running.
    /// </summary>
    public static async Task<int> RunInheritedAsync(ProcessCommand command, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(command.FileName) { UseShellExecute = false };
        if (command.WorkingDirectory is not null)
        {
            info.WorkingDirectory = command.WorkingDirectory;
        }
        foreach (var argument in command.Arguments)
        {
            info.ArgumentList.Add(argument);
        }
        Process? process = null;
        // The terminal sends Ctrl+C to the whole process group: the parent stays alive until the child has stopped.
        using var ignoreInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, signal => signal.Cancel = true);
        using var passTerm = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
            {
                signal.Cancel = true;
                if (Volatile.Read(ref process) is { } child)
                {
                    _ = KillUnix(child.Id, SigTerm);
                }
            });
        Process? started;
        try
        {
            started = Process.Start(info);
        }
        catch (Win32Exception e)
        {
            throw new CliProblemException(new CliProblem("not_found", "commandNotFound",
                $"Couldn't start {command.FileName}: {e.Message}",
                Hint: "Install it and make sure it is on the PATH."));
        }
        if (started is null)
        {
            throw new CliProblemException(new CliProblem("not_found", "commandNotFound", $"Couldn't start {command.FileName}."));
        }
        Volatile.Write(ref process, started);
        using (started)
        {
            await started.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            return started.ExitCode;
        }
    }
}
