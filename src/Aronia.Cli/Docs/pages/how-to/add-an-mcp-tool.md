# Add an MCP tool

Expose a custom C# operation as an MCP tool with the same permissions and confirmation rules as built-in tools.

> **At a glance**
>
> Declare an `[Operation]` and mark it with `[McpTool]` so both the remote and stdio MCP servers enforce the same permissions and confirmations as built-in tools.
>
> - `[McpTool(name)]` sets the snake-case tool name. `Title` defaults to the name with spaces, and `Description` defaults to the operation's `Summary` ([Declare the operation](/docs/how-to/add-an-mcp-tool#declare-the-operation)).
> - Every `[Operation]` must set `Effect` and `Scope`, or the build fails with `ARN0105`. Set `Permissions` for `admin`, custom scopes, or `Scopes.None` when the operation writes, or the build warns `ARN0106` ([Rules the build checks](/docs/how-to/add-an-mcp-tool#rules-the-build-checks)).
> - The stdio server calls operations over the Authoring API, so a tool needs `[HttpEndpoint]` to appear there. Set `Assistant = true` to expose it to the admin assistant as well.
> - Raw MCP C# SDK tools registered with `WithTools<T>()` work only on the remote server and bypass the operation executor. Use `[McpTool]` for anything that changes content ([Add an SDK tool on the remote server](/docs/how-to/add-an-mcp-tool#add-an-sdk-tool-on-the-remote-server)).
> - Verify by building without analyzer warnings, listing the server's tools, and calling the new tool ([Check that it worked](/docs/how-to/add-an-mcp-tool#check-that-it-worked)).

Expose a custom tool to agents by declaring an operation and marking it with `[McpTool]`. Both MCP servers list the tool with its input schema (plus `dryRun` and `confirmToken` for writes), annotations, and confirmation flow. Calls run through the operation executor as the signed-in user.

## Declare the operation

Mark the operation with `[Operation]`, give it an HTTP endpoint with `[HttpEndpoint]`, and name the tool with `[McpTool]`:

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;
using Aronia.Operations;

[Operation("sample.wordCount", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Count the words in a text.")]
[HttpEndpoint("POST", "sample/word-count")]
[McpTool("count_words", Title = "Count words", Description = "Count the words in a text.")]
[OperationExample("Count words", """{ "text": "Hello world" }""")]
public sealed record WordCount : IOperation<WordCountResult>
{
    public required string Text { get; init; }
}

public sealed record WordCountResult(int Words);

internal sealed class WordCountHandler : IOperationHandler<WordCount, WordCountResult>
{
    public ValueTask<WordCountResult> Handle(WordCount op, OperationContext ctx, CancellationToken ct) =>
        ValueTask.FromResult(new WordCountResult(op.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
}

[OperationCatalog]
public static partial class SampleOperations;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WordCount))]
[JsonSerializable(typeof(WordCountResult))]
public sealed partial class SampleJsonContext : JsonSerializerContext;
```

`[McpTool(name)]` takes a snake_case name. `Title` defaults to the name with spaces, and `Description` defaults to the operation's `Summary`. Write the description for the model so it knows what the tool does and when to use it.

## Register it on the host

Register the module's catalog on the host. The source generator fills in `Descriptors` and `AddHandlers`:

```csharp
builder.AddAronia(cms => cms
    // …
    .AddOperations(SampleOperations.Descriptors, SampleOperations.AddHandlers, SampleJsonContext.Default)
    .AddMcp());
```

## Rules the build checks

- Every `[Operation]` must set its `Effect` and `Scope`. Otherwise, the build fails with `ARN0105`. Use `Scope = Scopes.None` when signing in is enough.
- Set `Permissions` as well when `Scope` is `admin`, a custom scope, or `Scopes.None`. Those scopes require no permission on their own, so without `Permissions`, anyone who can sign in to the admin can run the operation regardless of role. The build warns (`ARN0106`) when such an operation writes. If it is meant for everyone, put `#pragma warning disable ARN0106` before its `[Operation]`.
- An operation with `NoAgents = true` is omitted from both MCP servers and the admin assistant even if it has `[McpTool]`. The executor refuses calls from agents and the assistant.
- `Effect`, `Destructive`, and `Idempotent` control the tool's [annotations](/docs/ref/mcp-tools#annotations) and whether calls use the [confirmation flow](/docs/ref/mcp-tools#dry-runs-confirmations-and-approvals). Declare `Effect.External` for anything that reaches outside Aronia, such as sending email. Agents then need a confirm token through every endpoint, including the Authoring API.
- The stdio server calls operations over the Authoring API, so a tool needs an `[HttpEndpoint]` to work there.
- Set `Assistant = true` to expose the tool to the [admin assistant](/docs/how-to/assistant) as well.
- Do not reuse a built-in tool's name. `whoami`, `describe_schema`, and earlier operation names are not listed again, but `preview_link` and the stdio-only tools are added after operations without a collision check, so a clash lists the name twice.

## Add an SDK tool on the remote server

The remote server can also host tools written against the MCP C# SDK alongside catalog tools:

```csharp
using System.ComponentModel;
using ModelContextProtocol.Server;

builder.AddAronia(cms => cms
    // …
    .AddMcp(mcp => mcp.WithTools<GreetingTools>()));

// In its own file, or after Program.cs's top-level statements:
[McpServerToolType]
public sealed class GreetingTools
{
    [McpServerTool(Name = "greet"), Description("Say hello.")]
    public static string Greet(string name) => $"Hello, {name}";
}
```

The stdio server does not list SDK tools. `mcp.Server` exposes the SDK's `IMcpServerBuilder` for other SDK configuration.

> **Warning: SDK tools bypass the operation executor**
>
> Tools written against the MCP C# SDK run as host code outside the operation executor, so permission checks, dry runs, and confirmations do not apply. For anything that changes content, declare an operation with `[McpTool]` instead.

## Check that it worked

1. Build the host and verify there are no `ARN0105` or `ARN0106` warnings for the operation.
2. Connect a client as described in [Connect an MCP client](/docs/how-to/connect-an-mcp-client).
3. List the server's tools and verify `count_words` appears with its arguments and annotations.
4. Call the tool. A read tool returns its result immediately. A write tool without `dryRun` or `confirmToken` goes through the dry-run and confirmation flow when its effect requires it.
5. If you use the stdio server, confirm that the operation has an `[HttpEndpoint]`. Without one, it works only on the remote server.

To see the full tool list and the annotation rules, read [MCP tools](/docs/ref/mcp-tools).

Source: https://getaronia.com/docs/how-to/add-an-mcp-tool
