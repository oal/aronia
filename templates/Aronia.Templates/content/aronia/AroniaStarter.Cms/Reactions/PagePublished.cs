using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Aronia.Events;
using Aronia.Jobs;

namespace AroniaStarter.Cms.Reactions;

// Reacting to events: a handler decides, a job does. The handler runs on the worker after a publish commits, and what it
// queues commits together with its place in the event log, so the job is queued exactly once. Keep handlers quick (they
// warn after 5 s and fail at their timeout): anything slow or outbound (HTTP calls, email) goes in a job, which has
// retries, a timeout and a run record (aronia jobs runs). Registered in Program.cs; see the handlers with
// aronia handlers ls, and parked events (a handler failing five times) with aronia handlers failures.

/// <summary>When a page is published, queues <see cref="AnnouncePage"/> with the page and its paths.</summary>
public sealed class OnPagePublished : IEventHandler
{
    public static EventHandlerDefinition Definition => new("pages.published", ["entry.published"])
    {
//#if (blog)
        Types = ["post"],
//#else
        Types = ["page"],
//#endif
        Description = "Queues pages.announce for each published page.",
    };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        var published = e.Payload<EntryPublishedPayload>();
        var paths = published.Routes.Select(route => route.Path).ToList();
        // Each publish queues its own run with the paths it published; the concurrency key runs one page's announcements
        // one at a time, in order. (A Key would instead return a run still waiting, with the paths of an earlier publish.)
        await context.Jobs.QueueAsync<AnnouncePage, AnnouncePageInput>(new(e.Event.EntryId!.Value, paths),
            new() { ConcurrencyKey = $"page:{e.Event.EntryId}" }, cancellationToken);
    }
}

/// <summary>The input of <see cref="AnnouncePage"/>: stored on its run, and what aronia jobs run --input takes.</summary>
public sealed record AnnouncePageInput(Guid Entry, IReadOnlyList<string> Paths);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AnnouncePageInput))]
public sealed partial class ReactionsJson : JsonSerializerContext;

/// <summary>
/// Announces a published page. It only logs here: post to a chat channel, ping a search engine or send an email instead
/// (a failure is retried, up to <see cref="JobDefinition.MaxAttempts"/>). To change content, run an operation with
/// <c>context.ExecuteAsync</c>; it runs as <c>system:pages.announce</c>, which may only read until Aronia:Access:Grants
/// grants it more.
/// </summary>
public sealed class AnnouncePage(ILogger<AnnouncePage> logger) : IJob<AnnouncePageInput>
{
    public static JobDefinition Definition => new("pages.announce", null) { Description = "Announces a published page." };

    public static JsonTypeInfo<AnnouncePageInput> InputType => ReactionsJson.Default.AnnouncePageInput;

    public Task<JsonNode?> RunAsync(JobContext context, AnnouncePageInput? input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        logger.LogInformation("Published page {Entry} at {Paths}", input.Entry, string.Join(", ", input.Paths));
        return Task.FromResult<JsonNode?>(new JsonObject { ["paths"] = input.Paths.Count });
    }
}
