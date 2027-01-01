# Agents

How agents connect via the CLI and MCP, and the core rules governing every write.

> **At a glance**
>
> Agents run the same shared operation catalog as the admin UI and Authoring API, so they follow the same permissions, validation rules, and review gates as your team.
>
> - Connect coding agents through [`dotnet aronia`](/docs/topics/agents#the-cli) (which auto-switches to an agent token in detected agent environments), remote clients via OAuth 2.1 at [`/mcp`](/docs/topics/agents#mcp), or editors through [the admin assistant](/docs/topics/agents#the-admin-assistant).
> - Run `dotnet aronia skill install` to write [the generated skill](/docs/how-to/connect-an-mcp-client#install-the-agent-skill) (`SKILL.md` and `reference.md`) with your project's content types, plan formats, and safety rules.
> - By default, untargeted agent edits land in an isolated changeset. In the CLI, when piped, with `--json`, or for an agent, publishing or destructive commands that need a confirm token stop with exit code `6` (`needs_confirmation`) until confirmed with a single-use `--confirm <token>`; on an interactive terminal the CLI shows the dry run and asks first ([built-in guardrails](/docs/topics/agents#built-in-guardrails)).
> - Non-terminal CLI runs (or `--json`) return a single JSON object with stable [exit codes](/docs/ref/problems#cli-output-contract-and-exit-codes); exit code `3` (`refused`) is a final permission or policy refusal that agents should report rather than retry.

Agents use the same operations as your team: they model content, write, translate, preview, and hand off finished work for review under the same permissions, validation, and review gates. This page explains the three ways to connect an agent and the rules that constrain every agent write. For the full tool list, see [MCP tools](/docs/ref/mcp-tools); to give agents a tool of your own, see [Add an MCP tool](/docs/how-to/add-an-mcp-tool).

## Three ways to work with an agent

### The CLI

Coding agents working inside your repo run [`dotnet aronia`](/docs/ref/cli) directly. When the CLI detects an agent environment (`CLAUDECODE`, `CODEX_SANDBOX`, `CURSOR_AGENT`, `GEMINI_CLI`, or `ARONIA_AGENT=1`), it automatically switches to an agent token instead of your personal token. Set `ARONIA_AGENT=0` to force personal mode.

Run `dotnet aronia skill install` to generate an agent skill from the host's operation catalog and your project's schema. See [Install the agent skill](/docs/how-to/connect-an-mcp-client#install-the-agent-skill).

### MCP

A host that calls `AddMcp()` exposes a remote MCP server at `/mcp`. Assistants authenticate over OAuth 2.1 on your behalf through a consent screen showing the exact permissions requested.

For local coding agents, `dotnet aronia mcp` provides a stdio MCP server backed by the CLI's agent token. Both serve the `[McpTool]` operations projected from the operation catalog, excluding `NoAgents` operations, plus hand-written `whoami`, `describe_schema`, and `preview_link` tools; the stdio server also adds `upload_asset`, `schema_status`, `schema_plan`, and `codegen`. [MCP tools](/docs/ref/mcp-tools) lists every tool, its arguments, and the permission it needs.

When remote assistants finish staging edits, they return clickable preview links using each site's preview address. That address is the site's origin, or `Aronia:Sites:{site}:PreviewUrl` when previews run elsewhere (see [Live preview](/docs/topics/preview)). When the agent finishes, it returns a preview link so you can inspect the result on the live site and either publish it or request another pass.

To set up a client, see [Connect an MCP client](/docs/how-to/connect-an-mcp-client).

### The admin assistant

A host that calls `AddAssistant()` provides an agent directly in the admin for editors who don't connect their own. It runs on a model you configure. By default it creates its own changeset on the first write, but the person can choose an existing open changeset when starting a conversation. Editors can read [The assistant](/docs/editor-guide/assistant); to set it up, see [Add the admin assistant](/docs/how-to/assistant).

## Built-in guardrails

By default, agent edits land in the agent's own [changeset](/docs/topics/changesets). They do not touch the shared draft or live content.

An agent's successful write shows it as present on the entry for a minute, with the person's name, the client's name, and the changeset, for up to the first 50 entries an operation writes. `presence.report` and `presence.leave` refuse agents (`agentNotAllowed`). When an agent changes a field someone has claimed, the result carries a `leasedBy` warning, or is refused with `draftLeased` when `Aronia:Leases:Blocking` is enabled. See [Editing together](/docs/editor-guide/together) and [Presence and live stream](/docs/ref/authoring-api#presence-and-live-stream).

In a piped, JSON, or agent run whose dry run issues a confirm token, publishing and destructive commands exit with code `6` instead of running immediately. The response includes the dry-run result and a `fix` command with `--confirm <token>`. A dry run issuing no token runs the command instead, and an interactive human is prompted instead of getting exit code `6`. An agent shows the dry run to the user and passes `--confirm` only after they agree. See [CLI output contract and exit codes](/docs/ref/problems#cli-output-contract-and-exit-codes).

Publishing can [require approval](/docs/tutorial/review-and-publish) with a fresh passkey check and an optional second reviewer. By default, agent clients require approval to publish in production. Human editors can publish agent changesets directly unless `Aronia:Approvals:AgentChangesets` is enabled.

Content stored inside entries is treated strictly as data and cannot alter tool permissions or behavior.

Source: https://getaronia.com/docs/topics/agents
