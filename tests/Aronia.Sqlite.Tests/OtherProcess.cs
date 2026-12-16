using System.Diagnostics;

namespace Aronia.Sqlite.Tests;

/// <summary>A process of its own with the database open (<see cref="Program"/>). What isn't stopped by then is killed on disposal.</summary>
internal sealed class OtherProcess : IAsyncDisposable
{
    public const string Argument = "--open-database";

    private readonly Process _process;

    private OtherProcess(Process process) => _process = process;

    public int Id => _process.Id;

    public static OtherProcess Start(string path, int waitSeconds = 0, bool writes = false)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput = true, RedirectStandardOutput = true };
        // The test runs under the dotnet host, or as an executable of its own.
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
        {
            start.ArgumentList.Add(typeof(OtherProcess).Assembly.Location);
        }
        foreach (var argument in new[] { Argument, path, waitSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), writes ? "writes" : "idles" })
        {
            start.ArgumentList.Add(argument);
        }
        return new OtherProcess(Process.Start(start)!);
    }

    public async Task<string> ReadAsync(CancellationToken ct) => await _process.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(60), ct) ?? "(ended)";

    /// <summary>Ends it as the system would (SIGKILL on Unix): nothing it might do at its end runs.</summary>
    public async Task KillAsync(CancellationToken ct)
    {
        _process.Kill();
        await _process.WaitForExitAsync(ct);
    }

    /// <summary>Asks it to stop, as a deploy does.</summary>
    public void Stop() => _process.StandardInput.Close();

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill();
            await _process.WaitForExitAsync(CancellationToken.None);
        }
        _process.Dispose();
    }
}
