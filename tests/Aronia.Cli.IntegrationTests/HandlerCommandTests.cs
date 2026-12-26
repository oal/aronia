using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Events;
using Aronia.Jobs;
using Aronia.Testing;
using Example.Model;

namespace Aronia.Cli.IntegrationTests;

public sealed record CliPingInput(Guid Entry);

[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CliPingInput))]
public sealed partial class CliTestJson : JsonSerializerContext;

/// <summary>A job with required typed input.</summary>
public sealed class CliPingJob : IJob<CliPingInput>
{
    public static JobDefinition Definition => new("cli.ping", null);

    public static JsonTypeInfo<CliPingInput> InputType => CliTestJson.Default.CliPingInput;

    public Task<JsonNode?> RunAsync(JobContext context, CliPingInput? input, CancellationToken cancellationToken) =>
        Task.FromResult<JsonNode?>(new JsonObject { ["entry"] = input?.Entry.ToString() });
}

/// <summary>A handler that always fails (parked after one attempt).</summary>
public sealed class CliFailingHandler : IEventHandler
{
    public static EventHandlerDefinition Definition => new("cli.failing", ["entry.created"]) { MaxAttempts = 1 };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) => throw new InvalidOperationException("always fails");
}

/// <summary>M18-A's verbs: <c>aronia handlers ls|failures|replay|skip|forget</c> and <c>aronia jobs run --input</c>.</summary>
public sealed class HandlerCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Jobs_run_takes_its_input_from_a_file_named_with_at()
    {
        await using var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>().AddJob<CliPingJob, CliPingInput>());
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var entry = Guid.NewGuid();
        var file = Path.Combine(cli.Home, "input.json");
        File.WriteAllText(file, $$"""
            {
              "entry": "{{entry}}"
            }
            """);
        var queued = await cli.RunAsync("jobs", "run", "cli.ping", "--input", $"@{file}", "--no-wait");
        queued.Ok();
        Assert.Equal(entry.ToString(), (string?)queued.Data!["input"]!["entry"]);

        var missing = await cli.RunAsync("jobs", "run", "cli.ping", "--input", $"@{Path.Combine(cli.Home, "missing.json")}", "--no-wait");
        Assert.Equal(1, missing.Exit);
        Assert.Equal(("usage", "fileNotFound"), ((string?)missing.Problem["code"], (string?)missing.Problem["reason"]));
    }

    [Fact]
    public async Task Handlers_verbs_list_show_replay_and_forget_and_jobs_run_takes_input()
    {
        await using var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>().AddJob<CliPingJob, CliPingInput>().AddEventHandler<CliFailingHandler>());
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        var show = (await cli.RunAsync("jobs", "show", "cli.ping")).Ok();
        Assert.True((bool)show.Data!["job"]!["inputRequired"]!);
        var bad = await cli.RunAsync("jobs", "run", "cli.ping", "--no-wait");
        Assert.NotEqual(0, bad.Exit);
        Assert.Equal("badInput", (string?)bad.Problem["reason"]);
        var entry = Guid.NewGuid();
        var queued = (await cli.RunAsync("jobs", "run", "cli.ping", "--input", $$"""{ "entry": "{{entry}}" }""", "--no-wait")).Ok();
        Assert.Equal(entry.ToString(), (string?)queued.Data!["input"]!["entry"]);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);

        (await cli.RunAsync("op", "entries.create", "--input", """{ "type": "author", "fields": { "name": "Kari" } }""")).Ok();
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        var list = (await cli.RunAsync("handlers", "ls")).Ok();
        var handler = Assert.Single(list.Data!["items"]!.AsArray())!;
        Assert.Equal("cli.failing", (string?)handler["name"]);
        Assert.Equal(1, (int)handler["parked"]!);
        var failures = (await cli.RunAsync("handlers", "failures", "cli.failing", "--state", "parked")).Ok();
        Assert.Contains("always fails", (string?)failures.Data!["items"]![0]!["error"], StringComparison.Ordinal);
        // Doctor names the parked event and what to run.
        var doctor = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        var parkedFinding = Assert.Single(doctor, f => (string?)f!["check"] == "handlers")!;
        Assert.Equal("warning", (string?)parkedFinding["severity"]);
        Assert.Contains("aronia handlers failures cli.failing", parkedFinding["fix"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(1, (int)(await cli.RunAsync("handlers", "replay", "cli.failing")).Ok().Data!["replaying"]!);
        var skip = await cli.RunAsync("handlers", "skip", "cli.failing");
        Assert.Equal("handlerNotBlocked", (string?)skip.Problem["reason"]);
        Assert.Equal("handlerDeclared", (string?)(await cli.RunAsync("handlers", "forget", "cli.failing")).Problem["reason"]);
    }
}
