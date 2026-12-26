using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

public sealed record ProbeOperation : IOperation<ProbeResult>
{
    public string? Value { get; init; }

    public bool? MustConfirm { get; init; }

    public bool? FailDryRun { get; init; }

    public bool? FailReal { get; init; }

    public bool? Barrier { get; init; }
}

public sealed record ProbeResult(string Value);

public sealed class ProbeControl
{
    public int DryRunArrivals;
    public int RealRuns;

    public TaskCompletionSource FirstDryRunEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource SecondDryRunEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource FirstCommitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class ProbeOperationHandler(ProbeControl control) : IOperationHandler<ProbeOperation, ProbeResult>
{
    public async ValueTask<ProbeResult> Handle(ProbeOperation op, OperationContext ctx, CancellationToken ct)
    {
        if (ctx.DryRun && op.Barrier == true)
        {
            var arrival = Interlocked.Increment(ref control.DryRunArrivals);
            if (arrival == 1)
            {
                control.FirstDryRunEntered.TrySetResult();
                await control.SecondDryRunEntered.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }
            else if (arrival == 2)
            {
                control.SecondDryRunEntered.TrySetResult();
                await control.FirstCommitted.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
                throw Fail.Conflict(ConflictReason.ChangesetNotOpen, "The probe is not open.", "Retry.");
            }
        }
        if (ctx.DryRun && op.FailDryRun == true)
        {
            throw Fail.Conflict(ConflictReason.ChangesetNotOpen, "The probe is not open.", "Retry.");
        }
        if (op.MustConfirm == true)
        {
            ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "The probe needs confirming", "Confirming the probe.");
        }
        if (!ctx.DryRun)
        {
            Interlocked.Increment(ref control.RealRuns);
            if (op.FailReal == true)
            {
                throw Fail.Conflict(ConflictReason.ApprovalStale, "The probe changed.", "Run the dry run again.");
            }
            if (op.Barrier == true)
            {
                ctx.OnCommitted(() => control.FirstCommitted.TrySetResult());
            }
        }
        return new ProbeResult(op.Value ?? "probe");
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ProbeOperation))]
[JsonSerializable(typeof(ProbeResult))]
public sealed partial class ProbeJson : JsonSerializerContext;

/// <summary>
/// The executor's ExecuteConfirmedAsync itself: its option guards, what it records when its idempotency lookup finds
/// nothing, a replay or a refusal, and two concurrent calls with one key.
/// </summary>
public sealed class ExecuteConfirmedAsyncTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly OperationDescriptor ProbeDescriptor = OperationDescriptor.Create<ProbeOperation, ProbeResult, ProbeOperationHandler>(
        new OperationMetadata("confirmProbe.run", Effect.Write, Scopes.ContentWrite, "A probe for confirmation tests.", false), null);

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddJob<NotifyJob, NotifyInput>();
            cms.Services.AddSingleton<HandlerProbe>();
            cms.Services.AddSingleton<ProbeControl>();
            cms.AddOperations([ProbeDescriptor], services => services.AddTransient<ProbeOperationHandler>(), ProbeJson.Default);
        });

    [Fact]
    public async Task ExecuteConfirmedAsync_refuses_a_dry_run_and_a_callers_confirm_token_before_running()
    {
        await using var host = await StartAsync();
        var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Import" });
        var entry = await host.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage",
            Site = "main",
            Changeset = changeset.Id,
            Fields = new JsonObject { ["slug"] = "imported", ["heading"] = "Imported", ["publishedOn"] = "2027-03-01" },
        });

        var dry = await Assert.ThrowsAsync<ArgumentException>(() => host.Executor.ExecuteConfirmedAsync(
            new AbandonChangeset { Changeset = changeset.Id }, new ExecutionOptions(host.Actor, DryRun: true), Ct));
        Assert.Contains("DryRun", dry.Message, StringComparison.Ordinal);
        var token = await Assert.ThrowsAsync<ArgumentException>(() => host.Executor.ExecuteConfirmedAsync(
            new AbandonChangeset { Changeset = changeset.Id }, new ExecutionOptions(host.Actor) { ConfirmToken = "arc_caller" }, Ct));
        Assert.Contains("ConfirmToken", token.Message, StringComparison.Ordinal);

        Assert.Equal(ChangesetStates.Open, (await host.ExecuteAsync(new GetChangeset { Changeset = changeset.Id })).State);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", entry.Entry.Id));
        Assert.Equal(0, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task ExecuteConfirmedAsync_records_one_real_execution_after_a_lookup_miss()
    {
        await using var host = await StartAsync();
        var control = host.Services.GetRequiredService<ProbeControl>();
        using var metrics = new OperationMetrics();
        using var spans = new OperationSpans();

        var result = await host.Executor.ExecuteConfirmedAsync(new ProbeOperation { Value = "first" },
            new ExecutionOptions(host.Actor) { IdempotencyKey = "miss-then-success" }, Ct);

        Assert.Equal("first", result.Value);
        Assert.Equal(1, control.RealRuns);
        var executions = metrics.Executions.ToList();
        Assert.Equal(2, executions.Count);
        Assert.Single(executions, m => m is { DryRun: true, Outcome: "ok" });
        Assert.Single(executions, m => m is { DryRun: false, Outcome: "ok" });
        Assert.Equal(2, metrics.Durations.Count);
        var recorded = spans.Spans.ToList();
        Assert.Equal(2, recorded.Count);
        Assert.Single(recorded, s => s is { DryRun: true, Outcome: "ok" });
        Assert.Single(recorded, s => s is { DryRun: false, Outcome: "ok" });
    }

    [Fact]
    public async Task ExecuteConfirmedAsync_records_nothing_for_the_lookup_when_the_real_call_conflicts()
    {
        await using var host = await StartAsync();
        using var metrics = new OperationMetrics();
        using var spans = new OperationSpans();

        var refused = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteConfirmedAsync(
            new ProbeOperation { FailReal = true }, new ExecutionOptions(host.Actor) { IdempotencyKey = "miss-then-conflict" }, Ct));

        Assert.Equal("conflict", refused.Problem.Code.WireName());
        Assert.Equal("approvalStale", refused.Problem.Reason);
        var executions = metrics.Executions.ToList();
        Assert.Equal(2, executions.Count);
        Assert.Contains(executions, m => m is { DryRun: true, Outcome: "ok" });
        Assert.Contains(executions, m => m is { DryRun: false, Outcome: "conflict" });
        Assert.DoesNotContain(executions, m => m is { DryRun: false, Outcome: "ok" });
        Assert.Equal(2, metrics.Durations.Count);
        var recorded = spans.Spans.ToList();
        Assert.Equal(2, recorded.Count);
        Assert.DoesNotContain(recorded, s => s is { DryRun: false, Outcome: "ok" });
    }

    [Fact]
    public async Task ExecuteConfirmedAsync_records_nothing_for_the_lookup_when_the_dry_run_conflicts()
    {
        await using var host = await StartAsync();
        using var metrics = new OperationMetrics();
        using var spans = new OperationSpans();

        var refused = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteConfirmedAsync(
            new ProbeOperation { FailDryRun = true }, new ExecutionOptions(host.Actor) { IdempotencyKey = "miss-then-dry-conflict" }, Ct));

        Assert.Equal("conflict", refused.Problem.Code.WireName());
        Assert.Equal("changesetNotOpen", refused.Problem.Reason);
        Assert.Equal(new MetricSample("conflict", true), Assert.Single(metrics.Executions));
        Assert.Equal(new MetricSample("conflict", true), Assert.Single(metrics.Durations));
        Assert.Equal(new SpanSample("conflict", true), Assert.Single(spans.Spans));
    }

    [Fact]
    public async Task ExecuteConfirmedAsync_records_a_found_replay_once()
    {
        await using var host = await StartAsync();
        var control = host.Services.GetRequiredService<ProbeControl>();
        var options = new ExecutionOptions(host.Actor) { IdempotencyKey = "found-replay" };
        await host.Executor.ExecuteConfirmedAsync(new ProbeOperation { Value = "stored" }, options, Ct);
        using var metrics = new OperationMetrics();
        using var spans = new OperationSpans();

        var result = await host.Executor.ExecuteConfirmedAsync(new ProbeOperation { Value = "stored" }, options, Ct);

        Assert.Equal("stored", result.Value);
        Assert.Equal(1, control.RealRuns);
        Assert.Equal(new MetricSample("ok", false), Assert.Single(metrics.Executions));
        Assert.Equal(new MetricSample("ok", false), Assert.Single(metrics.Durations));
        Assert.Equal(new SpanSample("ok", false), Assert.Single(spans.Spans));
    }

    [Fact]
    public async Task ExecuteConfirmedAsync_records_a_refused_lookup_once()
    {
        await using var host = await StartAsync();
        using var metrics = new OperationMetrics();
        using var spans = new OperationSpans();
        var actor = Actor.ForCode("test.no-grant", new Aronia.Operations.Access.AccessOptions());

        var refused = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteConfirmedAsync(
            new ProbeOperation(), new ExecutionOptions(actor) { IdempotencyKey = "refused-lookup" }, Ct));

        Assert.Equal("refused", refused.Problem.Code.WireName());
        Assert.Equal(new MetricSample("refused", false), Assert.Single(metrics.Executions));
        Assert.Equal(new MetricSample("refused", false), Assert.Single(metrics.Durations));
        Assert.Equal(new SpanSample("refused", false), Assert.Single(spans.Spans));
    }

    [Fact]
    public async Task Concurrent_confirmed_calls_with_one_key_return_the_first_result_when_one_commits_before_the_others_dry_run()
    {
        await using var host = await StartAsync();
        var control = host.Services.GetRequiredService<ProbeControl>();
        var options = new ExecutionOptions(host.Actor) { IdempotencyKey = "concurrent-key" };

        var first = host.Executor.ExecuteConfirmedAsync(new ProbeOperation { Value = "same", Barrier = true }, options, Ct);
        await control.FirstDryRunEntered.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var second = host.Executor.ExecuteConfirmedAsync(new ProbeOperation { Value = "same", Barrier = true }, options, Ct);
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.All(results, result => Assert.Equal("same", result.Value));
        Assert.Equal(2, control.DryRunArrivals);
        Assert.Equal(1, control.RealRuns);
    }

    private sealed record MetricSample(string Outcome, bool DryRun);

    private sealed record SpanSample(string Outcome, bool DryRun);

    private sealed class OperationMetrics : IDisposable
    {
        private readonly MeterListener _listener = new();

        public OperationMetrics()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == OperationExecutor.Meter && instrument.Name is "aronia.operation.executions" or "aronia.operation.duration")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Record(instrument, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument, tags));
            _listener.Start();
        }

        public ConcurrentQueue<MetricSample> Executions { get; } = new();

        public ConcurrentQueue<MetricSample> Durations { get; } = new();

        private void Record(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? operation = null;
            string? outcome = null;
            var dryRun = false;
            foreach (var tag in tags)
            {
                switch (tag.Key)
                {
                    case "aronia.operation":
                        operation = tag.Value as string;
                        break;
                    case "aronia.outcome":
                        outcome = tag.Value as string;
                        break;
                    case "aronia.dry_run":
                        dryRun = tag.Value is true;
                        break;
                }
            }
            if (operation != "confirmProbe.run")
            {
                return;
            }
            var sample = new MetricSample(outcome ?? "", dryRun);
            if (instrument.Name == "aronia.operation.executions")
            {
                Executions.Enqueue(sample);
            }
            else if (instrument.Name == "aronia.operation.duration")
            {
                Durations.Enqueue(sample);
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class OperationSpans : IDisposable
    {
        private readonly ActivityListener _listener;

        public OperationSpans()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source == OperationExecutor.ActivitySource,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.OperationName == "aronia confirmProbe.run")
                    {
                        Spans.Enqueue(new SpanSample(activity.GetTagItem("aronia.outcome") as string ?? "", activity.GetTagItem("aronia.dry_run") is true));
                    }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public ConcurrentQueue<SpanSample> Spans { get; } = new();

        public void Dispose() => _listener.Dispose();
    }
}
