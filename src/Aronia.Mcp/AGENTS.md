# The MCP servers

- The remote MCP server and the stdio one share their tool definitions: a curated tool is `[McpTool(name, Title =,
  Description =)]` on its core operation, and both servers read it (with `McpToolRules`' annotations) from the catalog.
  Add a tool there, not in `src/Aronia.Cli/Mcp/McpTools.cs` or `src/Aronia.Mcp/McpToolset.cs` (those hold only the
  composite and developer tools). The agent rules live in `AgentRules` (core) and `SkillGenerator.Rules` (CLI), kept
  equal by a test.
- The SDK keeps the MCP sessions; what bounds them is ours ([08](../../docs/spec/08-agents.md#sessions)): `McpMessages` (how large a message may be,
  before the SDK reads it) and `McpSessions` (how many a person has; it ends one through the SDK's own `DELETE`). Anything new a session keeps
  of what a client sends needs a bound there. Tests: `RemoteMcpTests.Sessions.cs`.
- `AgentTools` (`Aronia.AspNetCore`) is what both MCP servers' host side and the admin's assistant do to a tool's input and result: a change there is a change for both.
