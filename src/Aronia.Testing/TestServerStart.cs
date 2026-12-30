using System.Globalization;

namespace Aronia.Testing;

/// <summary>
/// The time limit on starting a test server or test container, retries included. The message says what was started and the ways
/// on; <c>ARONIA_TEST_START_TIMEOUT</c> raises the limit, in seconds, for a slow first image pull.
/// </summary>
internal static class TestServerStart
{
    public const string TimeoutEnvironmentVariable = "ARONIA_TEST_START_TIMEOUT";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);

    /// <summary>The largest timeout a timer accepts, with margin below <see cref="uint.MaxValue"/> milliseconds.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromDays(49);

    internal sealed class StartTimeoutException(string message) : TimeoutException(message);

    public static TimeSpan Timeout(Func<string, string?>? getEnvironmentVariable = null) =>
        ParseTimeout((getEnvironmentVariable ?? Environment.GetEnvironmentVariable)(TimeoutEnvironmentVariable));

    internal static TimeSpan ParseTimeout(string? value)
    {
        if (!int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
        {
            return DefaultTimeout;
        }
        var timeout = TimeSpan.FromSeconds(seconds);
        return timeout > MaxTimeout ? MaxTimeout : timeout;
    }

    internal static async Task RunAsync(string what, TimeSpan timeout, TimeProvider clock,
        Func<CancellationToken, Task> start, CancellationToken cancellationToken = default) =>
        await RunAsync(what, timeout, clock, async token =>
        {
            await start(token).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);

    internal static async Task<T> RunAsync<T>(string what, TimeSpan timeout, TimeProvider clock,
        Func<CancellationToken, Task<T>> start, CancellationToken cancellationToken = default,
        Action<Exception>? abandonedException = null)
    {
        using var timeoutSource = new CancellationTokenSource(timeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var startTask = start(linked.Token);
        try
        {
            return await startTask.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The start may finish or fail after the test run has stopped waiting, on either the timeout or caller-cancellation
            // path; observe its exception so it cannot become an unobserved task exception.
            ObserveAbandoned(startTask, abandonedException);
            if (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new StartTimeoutException(TimeoutMessage(what, timeout));
            }
            throw;
        }
    }

    private static void ObserveAbandoned(Task task, Action<Exception>? abandonedException)
    {
        _ = task.ContinueWith(
            continuation =>
            {
                if (continuation.Exception is { } exception)
                {
                    abandonedException?.Invoke(exception);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal static string TimeoutMessage(string what, TimeSpan timeout) =>
        $"Starting {what} took longer than {Duration(timeout)}, retries included, so the test run stopped waiting. "
        + "For the Postgres test server, set ARONIA_TEST_POSTGRES or ARONIA_TEST_PGVECTOR to a superuser connection string to use a server of your own. "
        + "On rootless Podman, set TESTCONTAINERS_RYUK_DISABLED=true if Testcontainers' Ryuk reaper hangs, or set log_driver = \"k8s-file\" under [containers] in containers.conf and restart Podman's service. "
        + $"To wait longer, set {TimeoutEnvironmentVariable} to a number of seconds (the default is {Duration(DefaultTimeout)}). See docs/spec/11-dx-testing.md.";

    private static string Duration(TimeSpan timeout)
    {
        var seconds = (int)Math.Ceiling(timeout.TotalSeconds);
        if (seconds >= 86400 && seconds % 86400 == 0)
        {
            var days = seconds / 86400;
            return $"{days} {(days == 1 ? "day" : "days")}";
        }
        if (seconds >= 3600 && seconds % 3600 == 0)
        {
            var hours = seconds / 3600;
            return $"{hours} {(hours == 1 ? "hour" : "hours")}";
        }
        if (seconds >= 60 && seconds % 60 == 0)
        {
            var minutes = seconds / 60;
            return $"{minutes} {(minutes == 1 ? "minute" : "minutes")}";
        }
        return $"{seconds} {(seconds == 1 ? "second" : "seconds")}";
    }
}

/// <summary>
/// One shared test server started on first use. The time limit covers the whole start; a start that times out is remembered,
/// so every later test that needs the same server fails at once with the same message instead of waiting again. Any other
/// failure is not remembered, so a later caller may try again.
/// </summary>
internal sealed class SharedServerStart<T> where T : class
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private T? _server;
    private string? _timeout;

    public async Task<T> GetAsync(
        Func<CancellationToken, Task<T>> start,
        string what,
        TimeSpan? timeout = null,
        TimeProvider? clock = null,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken cancellationToken = default,
        Action<Exception>? abandonedException = null)
    {
        if (Volatile.Read(ref _server) is { } ready)
        {
            return ready;
        }
        if (Volatile.Read(ref _timeout) is { } failed)
        {
            throw new TestServerStart.StartTimeoutException(failed);
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _server) is { } existing)
            {
                return existing;
            }
            if (Volatile.Read(ref _timeout) is { } earlier)
            {
                throw new TestServerStart.StartTimeoutException(earlier);
            }
            var limit = timeout ?? TestServerStart.Timeout(getEnvironmentVariable);
            try
            {
                var server = await TestServerStart.RunAsync(what, limit, clock ?? TimeProvider.System, start, cancellationToken, abandonedException).ConfigureAwait(false);
                Volatile.Write(ref _server, server);
                return server;
            }
            catch (TestServerStart.StartTimeoutException e)
            {
                Volatile.Write(ref _timeout, e.Message);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets the server and any timeout, handing back the server so the caller can dispose it.</summary>
    public async ValueTask<T?> DetachAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var server = _server;
            Volatile.Write(ref _server, null);
            Volatile.Write(ref _timeout, null);
            return server;
        }
        finally
        {
            _gate.Release();
        }
    }
}
