using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Aronia.Cli.Output;

internal enum OutputFormat
{
    /// <summary>Readable summaries, for a person at a terminal.</summary>
    Text,

    /// <summary>One line of compact JSON per command.</summary>
    Json,

    /// <summary>One line of compact JSON per result, for commands that produce several (such as a watch).</summary>
    Jsonl,
}

/// <summary>The environment a command talked to, as the envelope's <c>meta.environment</c> reports it.</summary>
/// <param name="Kind">What the server declares (<c>development</c>, <c>production</c>…), or null when it wasn't asked.</param>
internal sealed record EnvironmentInfo(string Name, string? Kind);

/// <summary>
/// Writes results and problems in the output contract (docs/spec/08-agents.md#output-contract):
/// <c>{"ok":true,"data":…,"meta":…}</c> or <c>{"ok":false,"error":…,"meta":…}</c> as one line of JSON when piped,
/// readable text on a terminal.
/// </summary>
internal sealed class CliOutput(CliContext context, OutputFormat format)
{
    /// <summary>
    /// Text for a long-running command's log (<c>aronia dev</c>): results as text on stderr, like its notes, so stdout
    /// keeps only that command's own result.
    /// </summary>
    public static CliOutput Log(CliContext context) => new(context, OutputFormat.Text) { _textOut = context.Error };

    private TextWriter? _textOut;

    private TextWriter TextOut => _textOut ?? context.Out;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public OutputFormat Format { get; } = format;

    public bool IsJson => Format != OutputFormat.Text;

    /// <summary>Whether --json, --jsonl or --text chose the format (rather than a pipe or a terminal).</summary>
    public bool ExplicitFormat { get; init; }

    /// <summary>
    /// Set once raw bytes (a file) have started on stdout: warnings and problems then go to stderr as text, so
    /// nothing is appended to the bytes.
    /// </summary>
    public bool RawOutput { get; set; }

    /// <summary>Set once a command knows which environment it uses.</summary>
    public EnvironmentInfo? Environment { get; set; }

    /// <summary>Who the command acted as, <c>name (client)</c>, once the server said.</summary>
    public string? Actor { get; set; }

    /// <summary>The cursor of the next page, for list commands.</summary>
    public string? Next { get; set; }

    /// <summary>The changeset a write went to, when it went to one.</summary>
    public string? Changeset { get; set; }

    /// <summary>The confirm token a dry run returned (<c>Aronia-Confirm-Token</c>), for <c>--confirm</c>.</summary>
    public string? ConfirmToken { get; set; }

    /// <summary>Whether the result is a dry run's (nothing was kept).</summary>
    public bool DryRun { get; set; }

    /// <summary>The command line as typed (without the program name), for <c>fix</c> commands that repeat it.</summary>
    public string CommandLine { get; set; } = "";

    /// <summary>Warnings for <c>meta.warnings</c>: the CLI's own (strings) and the server's (objects).</summary>
    public List<JsonNode> Warnings { get; } = [];

    private readonly HashSet<string> _printedWarnings = [];

    public static string Version { get; } = ReadVersion();

    /// <summary>Picks the format: an explicit flag wins, otherwise text on a terminal and JSON when piped.</summary>
    public static OutputFormat Choose(bool json, bool jsonl, bool text, bool isTerminal) =>
        jsonl ? OutputFormat.Jsonl : json ? OutputFormat.Json : text ? OutputFormat.Text : isTerminal ? OutputFormat.Text : OutputFormat.Json;

    public void Result<T>(T data, JsonTypeInfo<T> typeInfo, string text, IReadOnlyList<string>? warnings = null)
    {
        foreach (var warning in warnings ?? [])
        {
            Warnings.Add(warning);
        }
        if (!IsJson)
        {
            Banner();
            TextOut.WriteLine(TerminalText.Safe(text));
            WriteTextWarnings();
            return;
        }
        context.Out.WriteLine(Envelope(writer =>
        {
            writer.WriteBoolean("ok", true);
            writer.WritePropertyName("data");
            JsonSerializer.Serialize(writer, data, typeInfo);
            WriteMeta(writer);
        }));
    }

    /// <summary>An API result as the envelope's <c>data</c>, exactly as the server returned it; <paramref name="text"/> is what a person sees.</summary>
    public void Result(JsonNode? data, string text)
    {
        if (!IsJson)
        {
            Banner();
            TextOut.WriteLine(TerminalText.Safe(text));
            if (DryRun)
            {
                context.Say("dry run: nothing was kept." + (ConfirmToken is { } token ? $" Confirm with --confirm {token}" : ""));
            }
            WriteTextWarnings();
            return;
        }
        context.Out.WriteLine(Envelope(writer =>
        {
            writer.WriteBoolean("ok", true);
            WriteNode(writer, "data", data);
            WriteMeta(writer);
        }));
    }

    /// <summary>One result of several, for <c>--jsonl</c> streams (a watch, a run's progress): a line per call.</summary>
    public void Line(JsonNode? data)
    {
        context.Out.WriteLine(Envelope(writer =>
        {
            writer.WriteBoolean("ok", true);
            WriteNode(writer, "data", data);
            WriteMeta(writer);
        }));
    }

    private bool _bannerShown;

    /// <summary>On a terminal, a banner before results from production, so it can't be mistaken for anything else.</summary>
    private void Banner()
    {
        if (!_bannerShown && Environment is { Kind: "production" } environment)
        {
            _bannerShown = true;
            context.Say($"*** PRODUCTION ({environment.Name}) ***");
        }
    }

    private void WriteTextWarnings() => PrintNewWarnings();

    /// <summary>Prints the warnings no earlier call printed (a long-running command's log).</summary>
    public void PrintNewWarnings()
    {
        // `aronia dev` generates code and refreshes the skill at the same time, on one log.
        lock (_printedWarnings)
        {
            foreach (var warning in Warnings.ToArray())
            {
                if (_printedWarnings.Add(warning.ToJsonString()))
                {
                    PrintWarning(warning);
                }
            }
        }
    }

    private void PrintWarning(JsonNode warning) => context.Say("warning: " + WarningText(warning));

    /// <summary>A warning's text, as text output prints it.</summary>
    public static string WarningText(JsonNode warning) =>
        warning is JsonValue value && value.TryGetValue<string>(out var text) ? text
            : (string?)warning["message"] ?? warning.ToJsonString();

    public void Problem(CliProblem problem)
    {
        if (!IsJson || RawOutput)
        {
            Banner();
            context.Say("error: " + problem.Message);
            if (problem.Hint is not null)
            {
                context.Say("  hint: " + problem.Hint);
            }
            if (problem.Fix?["command"] is JsonValue command)
            {
                context.Say("  fix:  " + command.GetValue<string>());
            }
            else if (problem.Fix is not null)
            {
                context.Say("  fix:  " + problem.Fix.ToJsonString());
            }
            context.Say($"  ({problem.Code}/{problem.Reason})");
            WriteTextWarnings();
            return;
        }
        context.Out.WriteLine(Envelope(writer =>
        {
            writer.WriteBoolean("ok", false);
            writer.WriteStartObject("error");
            writer.WriteString("code", problem.Code);
            writer.WriteString("reason", problem.Reason);
            writer.WriteString("message", problem.Message);
            WriteNullable(writer, "hint", problem.Hint);
            WriteNode(writer, "fix", problem.Fix);
            WriteNode(writer, "details", problem.Details ?? []);
            writer.WriteEndObject();
            WriteMeta(writer);
        }));
    }

    /// <summary>A line for a person, written to stderr so it never mixes with JSON on stdout.</summary>
    public void Note(string text)
    {
        if (!IsJson)
        {
            context.Say(text);
        }
    }

    private void WriteMeta(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("meta");
        if (Environment is { } environment)
        {
            writer.WriteStartObject("environment");
            writer.WriteString("name", environment.Name);
            WriteNullable(writer, "kind", environment.Kind);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("environment");
        }
        WriteNullable(writer, "actor", Actor);
        writer.WriteString("version", Version);
        WriteNullable(writer, "next", Next);
        writer.WriteStartArray("warnings");
        foreach (var warning in Warnings)
        {
            warning.WriteTo(writer);
        }
        writer.WriteEndArray();
        WriteNullable(writer, "changeset", Changeset);
        if (DryRun)
        {
            writer.WriteBoolean("dryRun", true);
        }
        if (ConfirmToken is not null)
        {
            writer.WriteString("confirmToken", ConfirmToken);
        }
        writer.WriteEndObject();
    }

    private static string Envelope(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteNode(Utf8JsonWriter writer, string name, JsonNode? node)
    {
        writer.WritePropertyName(name);
        if (node is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            node.WriteTo(writer);
        }
    }

    private static string ReadVersion()
    {
        var version = typeof(CliOutput).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }
}
