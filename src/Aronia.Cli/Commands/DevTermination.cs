using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Aronia.Cli.Commands;

/// <summary>
/// Process termination for <c>aronia dev</c>: Ctrl+C or SIGTERM starts its cleanup and waits for it to end, however long
/// it takes. A second Ctrl+C (or SIGTERM) ends the process at once, and what was still being stopped may keep running; a
/// note after two seconds says it is still stopping and what a second Ctrl+C does. Other commands keep System.CommandLine's termination handling.
/// With <c>--stop-on-stdin-end</c> the end of standard input is a first Ctrl+C too.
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

    /// <summary>
    /// Whether this run reads standard input for its end (<c>--stop-on-stdin-end</c>). Then nothing else may read it: dev asks
    /// no question, and each process it starts gets an input of its own.
    /// </summary>
    internal static readonly AsyncLocal<bool> WatchesInput = new();

    public static async Task<int> RunAsync(ParseResult parse, InvocationConfiguration configuration, CliContext context, CancellationToken cancellationToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var finished = new CancellationTokenSource();
        long first = 0;

        void Stop()
        {
            _ = stopping.CancelAsync();
            _ = NoticeWhenStillStoppingAsync(context, finished.Token);
        }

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
            Stop();
        }

        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        if (parse.GetValue<bool>(DevCommand.StopOnStdinEndOption))
        {
            WatchesInput.Value = true;
            // Not awaited: the read can't be interrupted, and may still wait when dev has ended for another reason.
            _ = Task.Run(() =>
            {
                ReadToEnd();
                // After a signal the end of the input asks for nothing new, so it never ends dev at once.
                if (Interlocked.CompareExchange(ref first, Stopwatch.GetTimestamp(), 0) == 0)
                {
                    Stop();
                }
            }, CancellationToken.None);
        }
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

    /// <summary>Reads standard input until it ends and drops what it reads. An input that can't be read has ended.</summary>
    private static void ReadToEnd()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            var buffer = new byte[256];
            while (input.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // It counts as the end.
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
