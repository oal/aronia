using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Hosting;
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

    /// <summary>A site's own configuration code threw while adding Aronia, before a host could be built.</summary>
    public Exception? ConfigurationFailure { get; private set; }

    private bool _started;

    public void RecordConfigurationFailure(Exception failure) => ConfigurationFailure = failure;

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
            if (key.Equals("json", StringComparison.Ordinal) && equals >= 0)
            {
                usage ??= "--json takes no value; write --json alone.";
            }
            else if (key.Length == 0 || !(key.Contains(':', StringComparison.Ordinal) || HostKeys.Contains(key, StringComparer.OrdinalIgnoreCase)))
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

    public void Register(IServiceCollection services)
    {
        // Run in the host lifetime's first step, before Host.StartAsync resolves any hosted service (the app's, a module's or a worker
        // loop's): resolving one can construct it, open a folder or touch the database before the check has even started.
        var lifetime = services.LastOrDefault(d => d.ServiceType == typeof(IHostLifetime));
        services.RemoveAll<IHostLifetime>();
        if (lifetime is not null)
        {
            services.AddSingleton<IHostLifetime>(sp => new SchemaCheckLifetime(this, sp, ResolveLifetime(lifetime, sp)));
        }
        // The last line of defence: a site that replaced the host lifetime and never called MapAronia reaches hosted services without the
        // check having run. Before any of them is constructed, end with an error instead of serving.
        services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(sp =>
        {
            AbandonStartup(sp);
            return new SchemaCheckDefence();
        }));

        static IHostLifetime ResolveLifetime(ServiceDescriptor descriptor, IServiceProvider services) => descriptor switch
        {
            { ImplementationInstance: IHostLifetime instance } => instance,
            { ImplementationFactory: { } factory } => (IHostLifetime)factory(services),
            { ImplementationType: { } type } => (IHostLifetime)ActivatorUtilities.CreateInstance(services, type),
            _ => throw new InvalidOperationException("The host has no IHostLifetime Aronia can hold the check in."),
        };
    }

    /// <summary>
    /// Called by <c>MapAronia</c>: when a site registered another <see cref="IHostLifetime"/> after <c>AddAronia</c> it replaced the
    /// check's, so the check runs here instead, before the host starts; when the check's lifetime is still the resolved one, it runs there.
    /// </summary>
    public static void RunFromMapAronia(IServiceProvider services)
    {
        if (Requested is not { } check || check._started || services.GetService<IHostLifetime>() is SchemaCheckLifetime)
        {
            return;
        }
        check.RunAndExit(services, services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
    }

    private async Task RunAndExitAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (_started)
        {
            return;
        }
        _started = true;
        var code = await RunAsync(services, Report, Console.Error, cancellationToken).ConfigureAwait(false);
        await Report.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        // Writes out what the loggers still hold.
        services.GetService<ILoggerFactory>()?.Dispose();
        Environment.Exit(code);
    }

    private void RunAndExit(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (_started)
        {
            return;
        }
        _started = true;
        var code = RunAsync(services, Report, Console.Error, cancellationToken).GetAwaiter().GetResult();
        Report.Flush();
        // Writes out what the loggers still hold.
        services.GetService<ILoggerFactory>()?.Dispose();
        Environment.Exit(code);
    }

    /// <summary>The check never ran before Host.StartAsync resolved hosted services: end with an error instead of serving.</summary>
    private void AbandonStartup(IServiceProvider services)
    {
        if (_started)
        {
            return;
        }
        _started = true;
        var code = Fail(services, Report, Console.Error, "internal", null,
            "The schema check couldn't run before the host started: call MapAronia(), or keep Aronia's host lifetime.", null, 1);
        Report.Flush();
        services.GetService<ILoggerFactory>()?.Dispose();
        Environment.Exit(code);
    }

    /// <summary>Runs the check, writes the report and returns the process's exit code.</summary>
    public async Task<int> RunAsync(IServiceProvider services, TextWriter report, TextWriter error, CancellationToken cancellationToken)
    {
        if (Usage is not null)
        {
            return Fail(services, report, error, "usage", "arguments", Usage, "schema check [--json]; configuration goes before --json, as --Section:Key=value.", 1);
        }
        try
        {
            if (ConfigurationFailure is { } failed)
            {
                return Fail(services, report, error, "usage", "invalidConfiguration", ConfigurationMessage(failed),
                    "Fix the host's configuration, then run the check again.", 1);
            }
            try
            {
                // As startup validates its options and storage before serving; MapAronia maps nothing during a check.
                AroniaStartupValidation.Validate(services, log: false);
                services.GetRequiredService<IStorage>();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Fail(services, report, error, "usage", "invalidConfiguration", ConfigurationMessage(ex),
                    "Fix the host's configuration, then run the check again.", 1);
            }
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

    /// <summary>A configuration failure as startup would report it, without a stack trace or a password from a connection string.</summary>
    private static string ConfigurationMessage(Exception ex) => ex switch
    {
        AroniaStartupException startup => Redact(startup.Message),
        OptionsValidationException options => "Aronia can't start: fix these configuration settings:\n" +
            string.Join("\n", options.Failures.Distinct(StringComparer.Ordinal).Select(line => "  - " + Redact(line))),
        _ when ConnectionStringFailure.Is(ex) => "Aronia can't start: the database connection string is invalid.",
        _ => "Aronia can't start: " + Redact(ex.Message.Trim()),
    };

    /// <summary>Removes password values from text that may quote a connection string.</summary>
    private static string Redact(string text)
    {
        var result = text;
        foreach (var key in new[] { "password", "pwd" })
        {
            for (var at = 0; (at = result.IndexOf(key, at, StringComparison.OrdinalIgnoreCase)) >= 0;)
            {
                var equals = at + key.Length;
                while (equals < result.Length && result[equals] is ' ' or '\t')
                {
                    equals++;
                }
                if (equals >= result.Length || result[equals] != '=')
                {
                    at += key.Length;
                    continue;
                }
                var start = equals + 1;
                while (start < result.Length && result[start] is ' ' or '\t')
                {
                    start++;
                }
                int end;
                if (start < result.Length && result[start] is '"' or '\'')
                {
                    var quote = result[start];
                    end = start + 1;
                    while (end < result.Length)
                    {
                        if (result[end] == quote)
                        {
                            if (end + 1 < result.Length && result[end + 1] == quote)
                            {
                                end += 2;
                                continue;
                            }
                            end++;
                            break;
                        }
                        end++;
                    }
                }
                else
                {
                    end = start;
                    while (end < result.Length && result[end] is not (';' or ' ' or '\t' or '"' or '\'' or '\n' or '\r'))
                    {
                        end++;
                    }
                }
                result = result[..start] + "***" + result[end..];
                at = start + 3;
            }
        }
        return result;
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
        message = Redact(message);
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
        HostInfo? host = null;
        try
        {
            host = services.GetService<HostInfo>();
        }
        catch (Exception ex) when (ex is OptionsValidationException or InvalidOperationException)
        {
            // Invalid configuration may keep HostInfo from being made; the envelope still goes out without it.
        }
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
            text.AppendLine("Approval: outside development destructive steps need a person's approval of this plan. Start a host with this build:");
            text.AppendLine("  it waits with the plan pending, reads work and writes are refused until the plan is applied. Have them approve it there");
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
    /// Runs the check as the host starts, before <see cref="IHostedService"/>s are resolved or started, the server's included, and
    /// then ends the process: the program's <c>app.Run()</c> doesn't return.
    /// </summary>
    private sealed class SchemaCheckLifetime(SchemaCheckCommand command, IServiceProvider services, IHostLifetime inner) : IHostLifetime
    {
        public async Task WaitForStartAsync(CancellationToken cancellationToken)
        {
            await inner.WaitForStartAsync(cancellationToken).ConfigureAwait(false);
            // The host's start token, and the stopping token that Ctrl+C and SIGTERM cancel.
            var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
            await command.RunAndExitAsync(services, linked.Token).ConfigureAwait(false);
        }

        public Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);
    }

    private sealed class SchemaCheckDefence : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
