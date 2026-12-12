using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Aronia.Events;
using Aronia.Jobs;

namespace Example.Cms;

// Demonstration reactions for the admin's System section (scripts/e2e-admin.sh turns them on with
// Example__Reactions__Enabled=true): an event handler that fails while a file exists, so an event can be parked and
// replayed on demand, and a job that takes input. Off by default, so nothing else sees them.

/// <summary>On each publish, fails while the file <c>Example:Reactions:FailWhile</c> names exists (and parks the event at once).</summary>
public sealed class DemoPublishHandler(IConfiguration configuration, ILogger<DemoPublishHandler> logger) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("demo.published", ["entry.published"])
    {
        MaxAttempts = 1,
        Description = "Logs each publish; fails while the file Example:Reactions:FailWhile names exists.",
    };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        if (configuration["Example:Reactions:FailWhile"] is { Length: > 0 } flag && File.Exists(flag))
        {
            throw new InvalidOperationException($"The demonstration handler fails while {Path.GetFileName(flag)} exists.");
        }
        logger.LogInformation("Published {Entry}", e.Event.EntryId);
        return Task.CompletedTask;
    }
}

/// <summary>The input of <see cref="DemoReportJob"/>.</summary>
public sealed record DemoReportInput(string Title, int? Count);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(DemoReportInput))]
public sealed partial class ReactionsJson : JsonSerializerContext;

/// <summary>A job with required input: it echoes what it was given.</summary>
public sealed class DemoReportJob : IJob<DemoReportInput>
{
    public static JobDefinition Definition => new("demo.report", null) { Description = "Writes a report with the title and count it is given." };

    public static JsonTypeInfo<DemoReportInput> InputType => ReactionsJson.Default.DemoReportInput;

    public Task<JsonNode?> RunAsync(JobContext context, DemoReportInput? input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        return Task.FromResult<JsonNode?>(new JsonObject { ["title"] = input.Title, ["count"] = input.Count ?? 1 });
    }
}
