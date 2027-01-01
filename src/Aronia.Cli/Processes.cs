using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Aronia.Cli;

/// <summary>
/// A child process to run: an executable and an argument list (never a shell string), the folder it runs in and
/// environment variables added to its own.
/// </summary>
internal sealed record ProcessCommand(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? Environment = null);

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
internal static class ChildProcess
{
    /// <summary>The exit code when the executable couldn't be started (as a shell reports a missing command).</summary>
    public const int NotFound = 127;

    public static async Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken)
    {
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
        foreach (var (key, value) in command.Environment ?? new Dictionary<string, string>())
        {
            info.Environment[key] = value;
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
            return new ProcessResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Runs a long-running child with this process's own streams, so it owns the terminal: it asks its questions and
    /// handles Ctrl+C itself. The parent ignores SIGINT and SIGTERM while the child runs and returns the child's exit
    /// code, so Ctrl+C ends the child gracefully instead of the parent first.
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
        foreach (var (key, value) in command.Environment ?? new Dictionary<string, string>())
        {
            info.Environment[key] = value;
        }
        // The terminal sends Ctrl+C to the whole process group: keep the parent alive until the child has stopped.
        using var ignoreInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, signal => signal.Cancel = true);
        using var ignoreTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => signal.Cancel = true);
        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (Win32Exception e)
        {
            throw new CliProblemException(new CliProblem("not_found", "commandNotFound",
                $"Couldn't start {command.FileName}: {e.Message}",
                Hint: "Install it and make sure it is on the PATH."));
        }
        if (process is null)
        {
            throw new CliProblemException(new CliProblem("not_found", "commandNotFound", $"Couldn't start {command.FileName}."));
        }
        using (process)
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            return process.ExitCode;
        }
    }
}
