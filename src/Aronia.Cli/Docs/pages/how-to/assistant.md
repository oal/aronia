# Add the admin assistant

Add an AI assistant to the admin UI: choose a model, set style guidelines, cap usage costs, and test it.

> **At a glance**
>
> `Aronia.Assistant` runs inside your host with server-side API keys and content writes only into a changeset under the signed-in user's permissions. It has no tool to publish or approve changes, and its edits count as agent work for approval policies.
>
> - Check data handling [before you start](/docs/how-to/assistant#before-you-start): user prompts and readable content go to your model provider, while `[PersonalData]` fields are stripped by default on a best-effort basis, though they can still appear in titles or slugs.
> - Call `AddAssistant()` alongside `AddAdmin()` and configure at least one model under `Aronia:Assistant:Models` when you [choose a model](/docs/how-to/assistant#choose-a-model); otherwise the assistant stays off.
> - Built-in `admin`, `editor`, and `author` roles include `assistant.use`, but you must add it to custom or overridden roles when you [decide who may use it](/docs/how-to/assistant#decide-who-may-use-it).
> - Set `DailyBudget` to [limit the cost](/docs/how-to/assistant#limit-the-cost) (there is no default cap), run the admin host as a single replica, and disable proxy buffering on `/api/authoring/v1/assistant/` when you [check that it works](/docs/how-to/assistant#check-that-it-works).

Install `Aronia.Assistant`, configure a model provider, set usage limits, and test the admin AI agent. Editors request changes in plain language, and the assistant applies edits inside a changeset (called a request in the admin) for review and publishing. For the editor workflow, see [The assistant](/docs/editor-guide/assistant).

The assistant runs inside your host and calls the model provider with an API key stored only on the host. If your team already uses an external AI tool, they can connect it via [MCP](/docs/topics/agents) alongside the assistant. MCP requires its own setup, so call [`AddMcp()`](/docs/how-to/connect-an-mcp-client) from `Aronia.Mcp` in addition to `AddAssistant()`.

## Before you start

Messages written by users and content read by the assistant are sent to your configured model provider. Members-only content is included whenever the signed-in user has access to it.

> **Warning: Personal data stripping is best-effort**
>
> Fields marked `[PersonalData]` are stripped from entry reads, diffs, and validation messages on a best-effort basis, though values can still appear in titles or slugs. Stripping is on by default. Set `Aronia:Assistant:SendPersonalData` to `true` to send `[PersonalData]` values to the model instead. Review your provider's data retention terms, or host a model on your own network.

## Install and register it

Add `Aronia.Assistant` at the same version as your other Aronia packages. In template projects, add the version to `Directory.Packages.props`:

```xml
<PackageVersion Include="Aronia.Assistant" Version="$(AroniaVersion)" />
```

Reference the package from the host project:

```xml
<PackageReference Include="Aronia.Assistant" />
```

Then call `AddAssistant()` alongside `AddAdmin()` in the host's `Program.cs`:

```csharp
using Aronia.Assistant;

builder.AddAronia(cms => cms
    .UsePostgres(connectionString)
    .AddContentModel<SiteModel>()
    .AddSite<MainSite>()
    .AddAdmin()
    .AddAssistant());
```

The assistant stays off until a model is configured.

## Choose a model

You can name your model configurations freely. The entry named `default` is used unless a user picks another model in the panel's **Assistant** tab when starting a conversation. If no model is named `default`, the first model by name is used.

### Anthropic

```json
{
  "Aronia": {
    "Assistant": {
      "Models": {
        "default": { "Protocol": "anthropic", "Model": "claude-sonnet-5-5" },
        "thorough": { "Protocol": "anthropic", "Model": "claude-opus-5-5", "Effort": "high" }
      }
    }
  }
}
```

Store each model's API key in environment variables or a secret store instead of `appsettings.json`:

```sh
Aronia__Assistant__Models__default__ApiKey=sk-ant-...
Aronia__Assistant__Models__thorough__ApiKey=sk-ant-...
```

API keys are never saved to the database, sent to the browser, or written to logs.

### OpenAI and compatible servers

The `openai` protocol uses the Chat Completions API, which works with OpenAI, Azure OpenAI, OpenRouter, Ollama, and vLLM. Set `Endpoint` to the server's base URL, or omit it to send requests to OpenAI. Your chosen model must support tool calls.

```json
{
  "Aronia": {
    "Assistant": {
      "Models": {
        "default": {
          "Protocol": "openai",
          "Endpoint": "http://models.internal.example.com:11434/v1",
          "Model": "your-model",
          "AllowPrivateNetwork": true
        }
      }
    }
  }
}
```

Outside development, the host blocks calls to loopback and private network addresses by default. Set `AllowPrivateNetwork` to `true` for models hosted on your internal network.

### Your own client

Any `IChatClient` from `Microsoft.Extensions.AI` is supported. Register it as a keyed singleton matching a configured model name, and the host uses it in place of the built-in client:

```csharp
builder.Services.AddKeyedSingleton<IChatClient>("default", myClient);
```

The key must still appear under `Aronia:Assistant:Models`, though `Model` can be omitted for a custom client. You are responsible for prompt caching and timeouts in your own client.

## Give it your house style

System instructions are prepended to every conversation to set tone, terminology, and rules. Store them in a Markdown file deployed with the host:

```json
{
  "Aronia": {
    "Assistant": { "InstructionsFile": "assistant.md" }
  }
}
```

```markdown
- Write in British English, in short sentences.
- Say "members", never "users".
- Leave the terms and conditions page alone.
```

Relative paths resolve against the host's content root, so make sure the file is copied to your publish output. Absolute paths are used as given. For short inline text in configuration, use `Instructions` instead.

> **Warning: Set only one of Instructions and InstructionsFile**
>
> Set only one of them. Setting both stops the host from starting.

Instructions guide model behavior but do not enforce access boundaries. Enforce restrictions with [permissions](/docs/ref/permissions).

## Decide who may use it

To use the assistant, a user needs the `assistant.use` permission. The built-in `admin`, `editor`, and `author` roles include it by default. Add it explicitly to any [custom role](/docs/ref/permissions) or any built-in role you override:

```json
{
  "Aronia": {
    "Access": {
      "Roles": {
        "translator": [ "content.read", "content.write", "assistant.use" ]
      }
    }
  }
}
```

The `assistant.use` permission grants no content permissions of its own. The assistant runs under the signed-in user's identity and re-checks their grants and limits before every step. It writes only to the conversation's changeset and has no tool to publish or approve changes. Changesets modified by the assistant are marked as agent work, so `Aronia:Approvals:AgentChangesets` and `Aronia:Approvals:FourEyes` apply.

## Limit the cost

Set `DailyBudget` to cap how many weighted tokens each user can spend per UTC day. By default there is no limit:

```json
{
  "Aronia": {
    "Assistant": { "DailyBudget": 2000000 }
  }
}
```

Token weights approximate provider pricing. The budget is checked before each model call, so the final call of a day can exceed the cap slightly. If a provider does not report token usage, the host charges a conservative upper estimate. See [Configuration](/docs/ref/configuration#admin-assistant-aronia-assistant) for `Weights`, `CacheTtl`, and the other assistant settings.

Other built-in limits apply as well, including a tool-call limit per turn (`MaxStepsPerTurn`), a conversation token cap (`MaxConversationTokens`), one active turn per user, and the `Assistant` rate-limit policy per actor and per network (counted per replica). [Configuration](/docs/ref/configuration#admin-assistant-aronia-assistant) lists their defaults and the weight formula. Limits are off by default in development via `Aronia:RateLimits:Enabled`.

The daily `assistant.usage.prune` job deletes token-count rows older than 90 days. If the job does not run, such as with no worker role, rows persist indefinitely ([Background jobs](/docs/topics/jobs)). The host does not store conversation messages. The `aronia.assistant.tokens` counter on the `Aronia.Assistant` meter exports the same counts by token kind to OpenTelemetry so you can track cache usage.

## Let it use your own tools

You can expose operations from your own modules to both the assistant and MCP by setting `Assistant = true` on `[McpTool]` (see [Add an MCP tool](/docs/how-to/add-an-mcp-tool)):

```csharp
[McpTool("check_stock", Assistant = true, Title = "Check stock", Description = "How many of a product are in stock.")]
```

The tool runs with the signed-in user's permissions. A write that has a `changeset` property receives the conversation's changeset ID, and the model does not see the property. A read tool keeps the property, so the model supplies the changeset to read.

While the tool cannot write Aronia content outside that changeset, your code controls any side effects in external systems. To make the admin prompt the user for confirmation before a tool with lasting side effects runs, have its dry run return a confirm token. Either call `ctx.RequireConfirmation(...)` in the handler, or set the effect to `Destructive` or `External`, which issue a token on any dry run. A publish effect only confirms when it changes published state. Setting `Destructive = true` on `[Operation]` alone is not enough.

## Check that it works

Run `dotnet aronia doctor` to verify whether the assistant is active and see how to resolve any issues. Doctor only reports on the assistant when it can connect to a host environment with a token holding `assistant.use`. Otherwise, it prints no assistant finding. Other errors from the assistant endpoint are reported as an `info` finding. The assistant is disabled when:

- No model is configured.
- The database was restored from another environment and has not been [adopted](/docs/topics/sync), except on a production host, whose policy keeps outbound calls on.
- The host is running in [site-only](/docs/how-to/site-only-hosts) mode.

> **Warning: Run the admin host as a single replica**
>
> Pending confirmation prompts live in the memory of the host instance that created them, so users must re-confirm if the host restarts. Another replica does not have them.

If replies appear all at once instead of streaming, a reverse proxy is buffering responses. The host sends `X-Accel-Buffering: no` for nginx. For other proxies, disable response buffering on `/api/authoring/v1/assistant/`.

## Test it

Use `ScriptedChatClient` from [`Aronia.Testing`](/docs/how-to/testing) to return predefined replies in tests without calling an external provider. Configure a model entry and register the scripted client under its name:

```csharp
using Aronia.Assistant;
using Aronia.Identity;
using Aronia.Testing;
using Microsoft.Extensions.AI;

var model = new ScriptedChatClient(
    ScriptedReply.Call("call_1", "find_entries", new { type = new[] { "article" } }),
    ScriptedReply.Say("You have three articles."));

await using var host = await AroniaTestHost.StartAsync<SiteModel>(
    cms =>
    {
        cms.AddSite<MainSite>().AddIdentity().AddAssistant();
        cms.Services.AddKeyedSingleton<IChatClient>("default", model);
    },
    listen: false,
    configuration: new Dictionary<string, string?>
    {
        ["Aronia:Access:Grants:kari@example.com:Roles:0"] = "editor",
        ["Aronia:Assistant:Models:default:Model"] = "scripted",
    });
```

After running, `model.Requests` contains every request sent by the host, including messages, tools, and instructions. A turn requires a session-bound token for a signed-in user holding `assistant.use`, and does not require the `admin` role. The shipped tests grant a test user the `editor` role, seed a user with a live session, issue a session-bound token with `AuthorizationServer.IssueSessionTokenAsync`, and call the turn endpoint through `host.CreateAuthoringClient(token)`.

Source: https://getaronia.com/docs/how-to/assistant
