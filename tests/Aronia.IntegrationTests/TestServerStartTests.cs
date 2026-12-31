using Microsoft.Extensions.Time.Testing;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Starting a shared test server under its time limit, on a fake start instead of a real container: the limit covers retries,
/// the environment raises it, and a timeout is remembered so other tests needing the server fail at once.
/// </summary>
public sealed class TestServerStartTests
{
    private const string What = "the Postgres test server docker.io/library/postgres:18";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_start_that_never_ends_times_out_and_says_what_was_started_and_the_ways_on()
    {
        var clock = new FakeTimeProvider();
        var shared = new SharedServerStart<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = shared.GetAsync(_ =>
        {
            started.SetResult();
            return new TaskCompletionSource<string>().Task;
        }, What, Limit, clock, cancellationToken: Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        clock.Advance(Limit);

        var failure = await Assert.ThrowsAnyAsync<TimeoutException>(() => start.WaitAsync(Ct));
        Assert.Contains(What, failure.Message, StringComparison.Ordinal);
        Assert.Contains("30 seconds", failure.Message, StringComparison.Ordinal);
        Assert.Contains("TESTCONTAINERS_RYUK_DISABLED=true", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ARONIA_TEST_POSTGRES", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ARONIA_TEST_PGVECTOR", failure.Message, StringComparison.Ordinal);
        Assert.Contains("log_driver = \"k8s-file\"", failure.Message, StringComparison.Ordinal);
        Assert.Contains("containers.conf", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ARONIA_TEST_START_TIMEOUT", failure.Message, StringComparison.Ordinal);
        Assert.Contains("docs/spec/11-dx-testing.md", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_slow_start_within_the_limit_succeeds()
    {
        var clock = new FakeTimeProvider();
        var shared = new SharedServerStart<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = shared.GetAsync(_ =>
        {
            started.SetResult();
            return release.Task;
        }, What, Limit, clock, cancellationToken: Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        clock.Advance(Limit - TimeSpan.FromSeconds(1));
        Assert.False(start.IsCompleted);
        release.SetResult("server");

        Assert.Equal("server", await start.WaitAsync(TimeSpan.FromSeconds(15), Ct));
    }

    [Fact]
    public async Task The_environment_variable_raises_the_limit()
    {
        var clock = new FakeTimeProvider();
        var shared = new SharedServerStart<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var environment = new Dictionary<string, string?> { ["ARONIA_TEST_START_TIMEOUT"] = "600" };
        var start = shared.GetAsync(_ =>
        {
            started.SetResult();
            return release.Task;
        }, What, timeout: null, clock: clock, getEnvironmentVariable: name => environment.GetValueOrDefault(name), cancellationToken: Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // Longer than the 3-minute default, shorter than the 10 minutes the variable sets.
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.False(start.IsCompleted);
        release.SetResult("server");

        Assert.Equal("server", await start.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.Equal(TimeSpan.FromMinutes(3), TestServerStart.DefaultTimeout);
        Assert.Equal(TimeSpan.FromMinutes(3), TestServerStart.ParseTimeout(null));
        Assert.Equal(TimeSpan.FromMinutes(10), TestServerStart.ParseTimeout("600"));
    }

    [Fact]
    public async Task An_extreme_timeout_is_clamped_to_the_largest_delay_and_does_not_throw()
    {
        Assert.Equal(TestServerStart.MaxTimeout, TestServerStart.ParseTimeout("5000000"));
        Assert.Equal(TestServerStart.MaxTimeout, TestServerStart.ParseTimeout("2147483647"));
        var clock = new FakeTimeProvider();
        var shared = new SharedServerStart<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var environment = new Dictionary<string, string?> { ["ARONIA_TEST_START_TIMEOUT"] = "5000000" };
        var start = shared.GetAsync(_ =>
        {
            started.SetResult();
            return release.Task;
        }, What, timeout: null, clock: clock, getEnvironmentVariable: name => environment.GetValueOrDefault(name), cancellationToken: Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        release.SetResult("server");

        Assert.Equal("server", await start.WaitAsync(TimeSpan.FromSeconds(15), Ct));
    }

    [Fact]
    public async Task A_start_abandoned_at_timeout_is_cancelled_and_its_later_failure_is_observed()
    {
        var clock = new FakeTimeProvider();
        var shared = new SharedServerStart<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = shared.GetAsync(token =>
        {
            started.SetResult();
            token.Register(() => cancelled.TrySetResult());
            return release.Task;
        }, What, Limit, clock, cancellationToken: Ct, abandonedException: exception => observed.TrySetResult(exception));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        clock.Advance(Limit);

        var failure = await Assert.ThrowsAnyAsync<TimeoutException>(() => start.WaitAsync(Ct));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        release.SetException(new InvalidOperationException("abandoned start failed"));
        var abandoned = await observed.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Contains("abandoned start failed", abandoned.ToString(), StringComparison.Ordinal);
        Assert.Contains("30 seconds", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_start_abandoned_by_caller_cancellation_is_cancelled_and_its_later_failure_is_observed()
    {
        var clock = new FakeTimeProvider();
        var shared = new SharedServerStart<string>();
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = shared.GetAsync(token =>
        {
            started.SetResult();
            token.Register(() => cancelled.TrySetResult());
            return release.Task;
        }, What, Limit, clock, cancellationToken: caller.Token, abandonedException: exception => observed.TrySetResult(exception));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(Ct));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        release.SetException(new InvalidOperationException("abandoned after caller cancellation"));
        var abandoned = await observed.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Contains("abandoned after caller cancellation", abandoned.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelling_the_start_disposes_the_container_in_the_background_and_ignores_cleanup_failures()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = ContainerRuntime.StartContainerWithCleanupAsync(_ =>
        {
            started.SetResult();
            return releaseStart.Task;
        }, () =>
        {
            disposed.SetResult();
            return Task.FromException(new InvalidOperationException("cleanup failed"));
        }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        cancellation.Cancel();

        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.False(start.IsCompleted);
        releaseStart.SetException(new InvalidOperationException("start failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => start.WaitAsync(TimeSpan.FromSeconds(15), Ct));
    }

    [Fact]
    public async Task The_vector_server_times_out_with_its_own_message_and_remembers_the_failure()
    {
        var clock = new FakeTimeProvider();
        var slot = new SharedServerStart<AroniaPostgres>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<AroniaPostgres>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var first = AroniaPostgres.GetVectorAsync(
            slot,
            _ =>
            {
                Interlocked.Increment(ref starts);
                started.SetResult();
                return never.Task;
            },
            timeout: Limit,
            clock: clock,
            getEnvironmentVariable: _ => null,
            cancellationToken: Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        clock.Advance(Limit);

        var failure = await Assert.ThrowsAnyAsync<TimeoutException>(() => first.WaitAsync(Ct));
        Assert.Contains("the pgvector Postgres test server docker.io/pgvector/pgvector:pg18", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ARONIA_TEST_POSTGRES", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ARONIA_TEST_START_TIMEOUT", failure.Message, StringComparison.Ordinal);
        var second = await Assert.ThrowsAnyAsync<TimeoutException>(() => AroniaPostgres.GetVectorAsync(
            slot,
            _ =>
            {
                Interlocked.Increment(ref starts);
                return Task.FromException<AroniaPostgres>(new InvalidOperationException("the pgvector server started again after timeout"));
            },
            timeout: Limit,
            clock: clock,
            getEnvironmentVariable: _ => null,
            cancellationToken: Ct).WaitAsync(Ct));
        Assert.Equal(failure.Message, second.Message);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task After_one_start_times_out_other_tests_waiting_for_it_fail_at_once_with_the_same_message()
    {
        var clock = new FakeTimeProvider();
        var shared = new SharedServerStart<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var first = shared.GetAsync(_ =>
        {
            Interlocked.Increment(ref starts);
            started.SetResult();
            return release.Task;
        }, What, Limit, clock, cancellationToken: Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        // Each GetAsync runs to its await on the held gate before returning its task, so all these are waiting for the first start.
        var waiters = Enumerable.Range(0, 4).Select(_ => shared.GetAsync(_ =>
        {
            Interlocked.Increment(ref starts);
            return Task.FromResult("another server");
        }, What, Limit, clock, cancellationToken: Ct)).ToArray();

        clock.Advance(Limit);

        var failure = await Assert.ThrowsAnyAsync<TimeoutException>(() => first.WaitAsync(Ct));
        var failures = await Task.WhenAll(waiters.Select(waiter => Assert.ThrowsAnyAsync<TimeoutException>(() => waiter.WaitAsync(Ct))));
        Assert.All(failures, waiter => Assert.Equal(failure.Message, waiter.Message));
        var later = await Assert.ThrowsAnyAsync<TimeoutException>(() => shared.GetAsync(_ =>
        {
            Interlocked.Increment(ref starts);
            return Task.FromResult("later server");
        }, What, Limit, clock, cancellationToken: Ct).WaitAsync(Ct));
        Assert.Equal(failure.Message, later.Message);
        Assert.Equal(1, starts);
    }
}
