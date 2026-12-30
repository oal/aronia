# The MCP servers

- The remote MCP server and the stdio one share their tool definitions: a curated tool is `[McpTool(name, Title =,
  Description =)]` on its core operation, and both servers read it (with `McpToolRules`' annotations) from the catalog.
  Add a tool there, not in `src/Aronia.Cli/Mcp/McpTools.cs` or `src/Aronia.Mcp/McpToolset.cs` (those hold only the
  composite and developer tools). The agent rules live in `AgentRules` (core) and `SkillGenerator.Rules` (CLI), kept
  equal by a test.
- The SDK keeps the MCP sessions; what bounds them is ours ([08](../../docs/spec/08-agents.md#sessions)): `McpMessages` (how large a message may be,
  before the SDK reads it) and `McpSessions` (how many a person has; it ends one through the SDK's own `DELETE`). Anything new a session keeps
  of what a client sends needs a bound there. Tests: `RemoteMcpTests.Sessions.cs`.
- What a tool looks like to an agent (its input schema and extras, a result's shape, an error's fields) is one contract for both MCP servers and the admin's
  assistant: `AgentTools.Contract.cs` (`Aronia.AspNetCore`), which `Aronia.Cli` compiles too, so it uses nothing of the core. Each host's own `AgentTools.cs`
  makes its problems. Change the contract with `tests/fixtures/agent-tools/cases.json`, never in one server.
