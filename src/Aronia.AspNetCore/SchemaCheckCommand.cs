using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aronia.Operations;
using Aronia.Operations.Schema;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.AspNetCore;

/// <summary>
/// <c>dotnet Site.dll schema check</c> (docs/spec/04-schema.md#checking-before-a-deploy): the site's own program run to say
/// whether it can be deployed to its database, instead of serving. <c>AddAronia</c> finds it in the process's arguments, so a
/// site needs no line of its own for it: the check runs where startup would, before anything starts, and ends the process
/// with its exit code. The report goes to standard output and everything else, logs included, to standard error.
/// </summary>
internal sealed class SchemaCheckCommand
{
    private static readonly string[] HostKeys = ["environment", "contentRoot", "applicationName", "urls"];
    private static readonly Lazy<SchemaCheckCommand?> FromProcess = new(() => Capture(Parse([.. Environment.GetCommandLineArgs().Skip(1)])));

    private SchemaCheckCommand(bool json, string? usage) => (Json, Usage) = (json, usage);

    public bool Json { get; }

    /// <summary>What is wrong with the arguments after <c>schema check</c>; the check doesn't run, and neither does the host.</summary>
    public string? Usage { get; }

    /// <summary>Where the report goes: standard output, which nothing else writes to once the command is taken.</summary>
    private TextWriter Report { get; set; } = TextWriter.Null;

    /// <summary>The command this process was started with, or null.</summary>
    public static SchemaCheckCommand? Requested => FromProcess.Value;

    /// <summary>
    /// The command in a program's arguments: <c>schema check</c> first, then its option <c>--json</c> and configuration as
    /// <c>--Section:Key=value</c>. Null for anything else, a third word included, so a program's own arguments are left alone.
    /// </summary>
    public static SchemaCheckCommand? Parse(IReadOnlyList<string> args)
    {
        if (args is not ["schema", "check", ..])
        {
            return null;
        }
        var json = false;
        string? usage = null;
        for (var i = 2; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith('-'))
            {
                return null;
            }
            if (arg == "--json")
            {
                json = true;
                if (i < args.Count - 1)
                {
                    // .NET's command line configuration would read what follows as its value, so a setting after it would be lost.
                    usage ??= "--json takes no value and goes last.";
                }
                continue;
            }
            var equals = arg.IndexOf('=', StringComparison.Ordinal);
            var key = arg.StartsWith("--", StringComparison.Ordinal) ? arg[2..(equals < 0 ? arg.Length : equals)] : "";
            if (key.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                usage ??= "--json takes no value and goes last.";
            }
            else if (key.Length == 0 || !(equals >= 0 || key.Contains(':', StringComparison.Ordinal) || HostKeys.Contains(key, StringComparer.OrdinalIgnoreCase)))
            {
                usage ??= $"Unknown option '{arg}'.";
            }
            else if (equals < 0)
            {
                if (i + 1 >= args.Count)
                {
                    usage ??= $"Option '{arg}' needs a value.";
                }
                else
                {
                    // Its value.
                    i++;
                }
            }
        }
        return new SchemaCheckCommand(json, usage);
    }

    /// <summary>Gives the report standard output to itself: whatever writes to the console from here on, a logger included, writes to standard error.</summary>
    private static SchemaCheckCommand? Capture(SchemaCheckCommand? command)
    {
        if (command is not null)
        {
            command.Report = Console.Out;
            Console.SetOut(Console.Error);
        }
        return command;
    }

    public void Register(IServiceCollection services) =>
        // First, so that no hosted service of the app's own starts before it.
        services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(sp => new Service(this, sp)));

    /// <summary>Runs the check, writes the report and returns the process's exit code.</summary>
    public async Task<int> RunAsync(IServiceProvider services, TextWriter report, TextWriter error, CancellationToken cancellationToken)
    {
        if (Usage is not null)
        {
            return Fail(services, report, error, "usage", "arguments", Usage, "schema check [--json]; configuration goes before --json, as --Section:Key=value.", 1);
        }
        try
        {
            var found = await new DeployCheck(services).RunAsync(error.WriteLine, cancellationToken).ConfigureAwait(false);
            Write(services, found, report);
            return ExitCode(found.Outcome);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Fail(services, report, error, "cancelled", null, "The check was stopped.", null, 130);
        }
#pragma warning disable CA1031 // Whatever it is, it ends in the report and an exit code, not a stack trace and the host.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return Fail(services, report, error, "internal", null, $"The check failed: {ex.GetType().Name}: {ex.Message}", null, 1);
        }
    }

    /// <summary>The CLI's exit codes (docs/spec/08-agents.md#output-contract).</summary>
    public static int ExitCode(DeployCheckOutcome outcome) => outcome switch
    {
        DeployCheckOutcome.Ok => 0,
        DeployCheckOutcome.Refused => 3,
        DeployCheckOutcome.Unchecked => 4,
        DeployCheckOutcome.GetterThrew => 5,
        DeployCheckOutcome.NeedsApproval => 6,
        _ => 1,
    };

    private int Fail(IServiceProvider services, TextWriter report, TextWriter error, string code, string? reason, string message, string? hint, int exit)
    {
        if (Json)
        {
            report.WriteLine(Envelope(services, null, Error(code, reason, message, hint), []).ToJsonString(Aronia.Json.AroniaJson.Options));
        }
        else
        {
            error.WriteLine("error: " + Safe(message));
            if (hint is not null)
            {
                error.WriteLine("hint: " + hint);
            }
        }
        return exit;
    }

    private static JsonObject Error(string code, string? reason, string message, string? hint) =>
        new() { ["code"] = code, ["reason"] = reason, ["message"] = message, ["hint"] = hint };

    private static JsonObject Envelope(IServiceProvider services, JsonObject? data, JsonObject? error, IReadOnlyList<string> warnings)
    {
        var host = services.GetService<HostInfo>();
        var said = new JsonArray();
        foreach (var warning in warnings)
        {
            said.Add((JsonNode)JsonValue.Create(warning)!);
        }
        var envelope = new JsonObject { ["ok"] = error is null };
        if (data is not null)
        {
            envelope["data"] = data;
        }
        if (error is not null)
        {
            envelope["error"] = error;
        }
        envelope["meta"] = new JsonObject
        {
            ["environment"] = host is null ? null : new JsonObject { ["name"] = host.Name, ["kind"] = host.Environment },
            ["version"] = typeof(OperationExecutor).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0],
            ["warnings"] = said,
        };
        return envelope;
    }

    private void Write(IServiceProvider services, DeployCheckReport found, TextWriter report)
    {
        if (Json)
        {
            // A check that couldn't finish and found nothing else is a failed command, as the CLI's envelope has it.
            var error = found.Outcome == DeployCheckOutcome.Unchecked
                ? Error("unavailable", found.UncheckedReason, string.Join(" ", found.Unchecked), null)
                : null;
            report.WriteLine(Envelope(services, found.ToJson(), error, found.Warnings).ToJsonString(Aronia.Json.AroniaJson.Options));
            return;
        }
        report.Write(Safe(Text(found)));
    }

    public static string Text(DeployCheckReport found)
    {
        var text = new StringBuilder();
        text.AppendLine(found.Outcome switch
        {
            DeployCheckOutcome.Ok => "Schema check: the deploy would go through.",
            DeployCheckOutcome.NeedsApproval => "Schema check: the plan needs a person's approval.",
            DeployCheckOutcome.Unchecked => "Schema check: couldn't check.",
            DeployCheckOutcome.GetterThrew => "Schema check: computed values can't be computed.",
            _ => "Schema check: the deploy would be refused.",
        });
        if (found.AppliedHash is { } applied)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Applied model {applied}, this build's {found.CodeHash}.");
        }
        if (found.Plan is { } plan)
        {
            text.AppendLine(plan.Steps.Count == 0 ? "Plan: nothing to apply." : string.Create(CultureInfo.InvariantCulture, $"Plan ({plan.Steps.Count} steps):"));
            foreach (var step in plan.Steps)
            {
                var marks = string.Join(", ", new[]
                {
                    step.ConsumerSafe ? null : "breaking",
                    step.ExpandCompatible ? null : "not expand-compatible",
                    step.Destructive ? "destructive" : null,
                    step.Supported ? null : "refused",
                }.OfType<string>());
                text.AppendLine(CultureInfo.InvariantCulture, $"  - {step.Description}{(marks.Length > 0 ? $" [{marks}]" : "")}");
                if (step.AffectedCount is > 0 and var count)
                {
                    text.AppendLine(CultureInfo.InvariantCulture, $"    affects {count}: {string.Join(", ", step.Affected.Take(5))}{(count > 5 ? ", …" : "")}");
                }
            }
        }
        // A refused step is listed with the plan already.
        var refusals = found.Refusals.Where(r => found.Plan?.Steps.Any(s => s.Description == r) != true).ToList();
        Section("Refused", refusals);
        if (found.Findings.Count > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Computed values that can't be computed ({found.Computed} published entries checked):");
            foreach (var finding in found.Findings)
            {
                var more = finding.Entries > finding.Ids.Count ? string.Create(CultureInfo.InvariantCulture, $" and {finding.Entries - finding.Ids.Count} more") : "";
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"  - {finding.Type}.{finding.Field}: {finding.Entries} {(finding.Entries == 1 ? "entry" : "entries")}: {string.Join(", ", finding.Ids)}{more}");
                text.AppendLine(CultureInfo.InvariantCulture, $"    first: {finding.Exception}: {finding.Message}");
            }
            text.AppendLine("  Correct and publish them on a host with the model that is applied now, or make the getter handle the value.");
        }
        else if (found.Computed > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Computed values: all of {found.Computed} published entries compute.");
        }
        if (found.ApprovalNeeded)
        {
            text.AppendLine("Approval: outside development destructive steps need a person's approval of this plan. Have them approve it on a running host");
            text.AppendLine(CultureInfo.InvariantCulture, $"  ({found.ApprovalPath}), then apply it with aronia schema apply --allow-destructive --plan {found.PlanHash}.");
        }
        Section("Not checked", found.Unchecked);
        Section("Warnings", found.Warnings);
        return text.ToString();

        void Section(string title, IReadOnlyList<string> lines)
        {
            if (lines.Count == 0)
            {
                return;
            }
            text.AppendLine(title + ":");
            foreach (var line in lines)
            {
                text.AppendLine("  - " + line);
            }
        }
    }

    /// <summary>Text never acts on the terminal: control characters (but tabs and line breaks) and changes of the text's direction are spelled out.</summary>
    private static string Safe(string text)
    {
        static bool Acts(char c) => (char.IsControl(c) && c is not ('\t' or '\n' or '\r')) || c is '\u061C' or (>= '\u200E' and <= '\u200F') or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
        if (!text.Any(Acts))
        {
            return text;
        }
        var safe = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (Acts(c))
            {
                safe.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
            else
            {
                safe.Append(c);
            }
        }
        return safe.ToString();
    }

    /// <summary>
    /// Runs the check as the host starts, before any <c>StartAsync</c>, the server's included, and then ends the process: the
    /// program's <c>app.Run()</c> doesn't return.
    /// </summary>
    private sealed class Service(SchemaCheckCommand command, IServiceProvider services) : IHostedLifecycleService
    {
        public async Task StartingAsync(CancellationToken cancellationToken)
        {
            var code = await command.RunAsync(services, command.Report, Console.Error, cancellationToken).ConfigureAwait(false);
            await command.Report.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            // Writes out what the loggers still hold.
            services.GetService<ILoggerFactory>()?.Dispose();
            Environment.Exit(code);
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
