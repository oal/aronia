using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Aronia.Cli.Commands;

/// <summary>
/// Process termination for <c>aronia dev</c>: Ctrl+C or SIGTERM starts its cleanup and waits for it to end, however long
/// it takes. A second Ctrl+C (or SIGTERM) ends the process at once, and what was still being stopped may keep running; a
/// note after two seconds says it is still stopping and what a second Ctrl+C does. Other commands keep System.CommandLine's termination handling.
/// </summary>
internal static class DevTermination
{
    internal const int SigIntExitCode = 130;
    internal const int SigTermExitCode = 143;

    /// <summary>How long cleanup may take before the terminal is told that a second Ctrl+C ends it at once.</summary>
    internal static readonly TimeSpan StillStoppingAfter = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A signal this soon after the first is the same one delivered again: <c>npm run</c> and the <c>dotnet</c> host pass on
    /// signals that the terminal or a supervisor already sent to the whole process group.
    /// </summary>
    internal static readonly TimeSpan SameSignalWithin = TimeSpan.FromMilliseconds(500);

    public static async Task<int> RunAsync(ParseResult parse, InvocationConfiguration configuration, CliContext context, CancellationToken cancellationToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var finished = new CancellationTokenSource();
        long first = 0;

        void OnSignal(PosixSignalContext signal)
        {
            signal.Cancel = true;
            var exitCode = signal.Signal == PosixSignal.SIGINT ? SigIntExitCode : SigTermExitCode;
            var now = Stopwatch.GetTimestamp();
            var started = Interlocked.CompareExchange(ref first, now, 0);
            if (started != 0)
            {
                if (Stopwatch.GetElapsedTime(started, now) >= SameSignalWithin)
                {
                    Environment.Exit(exitCode);
                }
                return;
            }
            _ = stopping.CancelAsync();
            _ = NoticeWhenStillStoppingAsync(context, finished.Token);
        }

        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        try
        {
            // Invoked after the registrations: the command runs synchronously up to its first wait, and may start processes there.
            return await parse.InvokeAsync(configuration, stopping.Token).ConfigureAwait(false);
        }
        finally
        {
            finished.Cancel();
        }
    }

    private static async Task NoticeWhenStillStoppingAsync(CliContext context, CancellationToken finished)
    {
        try
        {
            await Task.Delay(StillStoppingAfter, finished).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        context.Say($"{Invocation.Prefix} dev is still stopping. Press Ctrl+C again to stop at once, without finishing the cleanup.");
    }
}
