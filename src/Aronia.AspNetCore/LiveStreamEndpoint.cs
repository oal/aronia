using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Events;
using Aronia.Live;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.AspNetCore;

/// <summary>
/// The live stream (<c>live.stream</c>, docs/spec/13-admin.md#live-updates): server-sent events of hints filtered for
/// the person signed in. The operation has already authenticated and authorized the caller; this subscribes to the
/// process's feed, says <c>ready</c>, forwards what the follower delivers, keeps the connection alive, and checks
/// the actor again every <see cref="RecheckActor"/>, ending a revoked token's stream with <c>expired</c>.
/// </summary>
internal static class LiveStreamEndpoint
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan RecheckActor = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    public static async Task StreamAsync(HttpContext context, OperationDescriptor operation, Actor actor, LiveStream stream)
    {
        var services = context.RequestServices;
        var ct = context.RequestAborted;
        var limits = services.GetRequiredService<LiveStreamLimits>();
        using var lease = limits.TryAcquire(actor) ?? throw Fail.RateLimited(RateLimitedReason.TooManyStreams,
            "Too many live streams are open (for this token, for you, or on this host).", "Close other admin tabs, or try again shortly.");
        var log = services.GetRequiredService<IStorage>().EventLog;
        var end = await log.GetEndAsync(ct).ConfigureAwait(false);
        var sinceText = context.Request.Headers["Last-Event-ID"].FirstOrDefault() is { Length: > 0 } header ? header : stream.Since;
        EventCursor start;
        var startInvalid = false;
        var changed = false;
        if (string.IsNullOrEmpty(sinceText))
        {
            start = end;
        }
        else if (LiveCursor.TryParse(sinceText, out var since))
        {
            start = since;
            changed = end.IsAfter(since);
        }
        else
        {
            start = end;
            startInvalid = true;
        }
        // Take the presence and claim baseline before the stream starts, so a change after it is a difference.
        await services.GetRequiredService<LiveFeedFollower>().EnsureHoldsAsync(ct).ConfigureAwait(false);
        var feed = services.GetRequiredService<LiveFeed>();
        var subscriber = new LiveSubscriber(actor, start, startInvalid);
        using var registration = feed.Subscribe(subscriber);
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.Headers.CacheControl = "private, no-store";
        response.Headers["X-Accel-Buffering"] = "no";
        response.ContentType = "text/event-stream; charset=utf-8";
        await WriteAsync(context, $"retry: 3000\nid: {LiveCursor.Format(start)}\nevent: {LiveEvents.Ready}\ndata: {{\"changed\":{(changed ? "true" : "false")}}}\n\n").ConfigureAwait(false);
        var clock = services.GetRequiredService<TimeProvider>();
        var executor = services.GetRequiredService<OperationExecutor>();
        var lastWrite = clock.GetUtcNow();
        var lastCheck = lastWrite;
        // One wait, kept across ticks: a new one for each tick would stay on the subscriber until the next message.
        var wait = subscriber.WaitAsync(ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var tick = Task.Delay(Tick, clock, ct);
                await Task.WhenAny(wait, tick).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var wrote = false;
                while (subscriber.TryDequeue(out var message))
                {
                    var id = message.Id is { Length: > 0 } ? $"id: {message.Id}\n" : "";
                    await WriteAsync(context, $"{id}event: {message.Kind}\ndata: {message.Data}\n\n").ConfigureAwait(false);
                    wrote = true;
                }
                if (wait.IsCompleted)
                {
                    wait = subscriber.WaitAsync(ct);
                }
                var now = clock.GetUtcNow();
                if (wrote)
                {
                    lastWrite = now;
                }
                if (now - lastCheck >= RecheckActor)
                {
                    lastCheck = now;
                    try
                    {
                        var current = await executor.CurrentAsync(subscriber.Actor, ct).ConfigureAwait(false);
                        await executor.EnsureMayAsync(operation, new JsonObject(), current, ct).ConfigureAwait(false);
                        subscriber.Actor = current;
                    }
                    catch (ProblemException problem)
                    {
                        var reason = JsonEncodedText.Encode(problem.Problem.Reason ?? problem.Problem.Code.ToString());
                        await WriteAsync(context, $"event: {LiveEvents.Expired}\ndata: {{\"reason\":\"{reason}\"}}\n\n").ConfigureAwait(false);
                        return;
                    }
                }
                if (now - lastWrite >= KeepAlive)
                {
                    await WriteAsync(context, ": keep-alive\n\n").ConfigureAwait(false);
                    lastWrite = now;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client or the host went away.
        }
    }

    private static async Task WriteAsync(HttpContext context, string text)
    {
        await context.Response.WriteAsync(text, context.RequestAborted).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }
}
