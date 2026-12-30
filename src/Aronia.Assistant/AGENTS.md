# The admin assistant

- **The admin assistant (M22, [08](../../docs/spec/08-agents.md#the-admin-assistant-m22), ADRs 0034 and 0035).** The core marks the assistant's tools with
  `[McpTool(Assistant = true)]` (`GET /operations`' `mcpTool.assistant`; `list_tree` on `sites.tree` among them) and gives
  it `assistant.use`, `Actor.AssistantClient` with `Actor.Assistant` (a flag only the assistant's own actor sets, never a
  token's name; tests mark one with `TransformActors`; the person's own leases don't count against it, `EditLeases.Own`),
  `Actor.WithholdsPersonalData` (`EntryLoader.Withhold`, also run by the executor on every result, replay and
  thrown problem: a new result type that carries field values, or text from an exception or a receiver, gets a case there and a line in `WithheldResultTests`, which also runs every operation over an entry with such a value and one of each listed type through it), `Actor.ConfinedTo` (the one changeset the
  assistant's writes may touch; `ChangesetRules.EnsureWithin`, `outsideChangeset`), `changesets.list`'s `authorClient`, `AssistantRules` and the
  `assistant` rate policy (`AssistantCoreTests`; the property suite's `assistantWriter`). The package is `Aronia.Assistant`
  (`AddAssistant()`): `AssistantEndpoints` with the turn at `POST /api/authoring/v1/assistant/turns`, `AssistantTurn`'s loop,
  the `anthropic` and `openai` clients (requests written byte for byte in `Render`), `PointedElement` (the host reads a
  pointed field's value as the assistant's actor over the core's `Drafts.ReadPath`; the browser sends only where),
  `assistant_usage` and budgets, one running turn per person in `assistant_turns` (`AssistantTurnLease`), the session and
  rights read again before every step (`AssistantTurn.StepAsync`), and `PendingConfirmations` that answer a resent Apply from
  what the first did; every way a turn ends answers its open tool calls. A tool's definition,
  extras, result and errors are the contract it shares with both MCP servers, `AgentTools` ([Aronia.Mcp](../Aronia.Mcp/AGENTS.md)); its errors leave out `fix`,
  which can name a changeset it can't choose. Its tests are `tests/Aronia.IntegrationTests/Assistant` on `ScriptedChatClient`
  (`Aronia.Testing`), never a provider.
