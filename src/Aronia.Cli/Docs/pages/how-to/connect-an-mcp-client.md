# Connect an MCP client

Connect Claude Code, Codex, Cursor, Gemini CLI, or another MCP client to an Aronia host, sign in, and verify available tools.

> **At a glance**
>
> Aronia exposes both a remote HTTP MCP server at `/mcp` and a local stdio server through `dotnet aronia mcp`.
>
> - Remote clients connect to `/mcp` and sign in with OAuth 2.1. Register `AddMcp()` on the host and run `claude mcp add --transport http aronia https://cms.example.com/mcp` ([Connect to the remote server](/docs/how-to/connect-an-mcp-client#connect-to-the-remote-server)).
> - Local coding agents run `dotnet aronia mcp`, which checks `ARONIA_TOKEN`, a stored agent token, the local developer identity, and the user's sign-in in that order ([Connect to the stdio server](/docs/how-to/connect-an-mcp-client#connect-to-the-stdio-server)).
> - To add or update the project's agent files, see [Add agent files to an existing project](/docs/how-to/agent-files).
> - The stdio server starts even without credentials, but listing or calling tools fails. Tokens for `/mcp` and the Authoring API are not interchangeable ([Troubleshooting](/docs/how-to/connect-an-mcp-client#troubleshooting)).
> - Verify the setup by listing tools, calling `whoami` and `describe_schema`, and checking that stdio-only tools appear only on the stdio server ([Check that it worked](/docs/how-to/connect-an-mcp-client#check-that-it-worked)).

Connect Claude Code, Codex, Cursor, Gemini CLI, or another MCP client to an Aronia host, sign it in, and check which tools it can use. You can connect to the remote server over HTTP, run the stdio server through the `aronia` CLI, or add the project's agent files for a coding agent working in your repository: see [Add agent files to an existing project](/docs/how-to/agent-files).

## What you need

- A host with `AddMcp()` from `Aronia.Mcp`, and the host's URL for the remote server.
- For the stdio server, the `aronia` CLI and an `aronia.json` or environment to connect to.
- An MCP client or coding agent.

## Connect to the remote server

The remote server uses streamable HTTP at `/mcp`. On the host, call `AddMcp()`. `MapAronia()` maps the endpoint automatically, or you can call `MapAroniaMcp()` on its own.

To connect Claude Code:

```sh
claude mcp add --transport http aronia https://cms.example.com/mcp
```

The first connection requires OAuth authorization. The server responds with `401` and a `WWW-Authenticate` header pointing to `/.well-known/oauth-protected-resource/mcp` with the default scopes `content:read content:write`. Your client reads that metadata, registers using a Client ID Metadata Document or dynamic registration, signs you in, and shows a consent page.

The consent page offers the scopes the client requested, filtered to what your grants allow. Without a requested scope list, the server defaults to `content:read content:write`. Tool calls run as the signed-in user, narrowed to the scopes you consented to and marked as an agent whose client is the MCP host.

See [Remote server authentication](/docs/ref/mcp-tools#remote-server-authentication) for the full token rules.

## Connect to the stdio server

`dotnet aronia mcp` connects to the environment passed to `--env`. If you omit `--env`, it falls back in order to `ARONIA_ENV`, `local`, or the only environment in `aronia.json`. It selects credentials in this order:

1. `ARONIA_TOKEN`, when it is set.
2. The agent token stored for the environment (`dotnet aronia login --agent`).
3. On a development host reached over loopback, the local developer identity.
4. Otherwise, a new agent token minted with the user's stored sign-in (`dotnet aronia login`), then stored.

To run it from a `.mcp.json` next to `aronia.json`:

```json
{
  "mcpServers": {
    "aronia": { "command": "dotnet", "args": ["aronia", "mcp", "--env", "local"] }
  }
}
```

`--env` (or `ARONIA_ENV`) also accepts the host's URL directly. The stdio server fetches the host's operation catalog once when its tools are first listed or called, and keeps it until it exits. Closing standard input exits the server, even while waiting for a confirmation or approval response.

See [Stdio server authentication](/docs/ref/mcp-tools#stdio-server-authentication) for the server's token and instruction details.

## Troubleshooting

- **The stdio server starts but tools fail.** Without any of the credentials above, the server still starts. During `initialize`, it adds the sign-in problem and hint to the server instructions ("Not connected yet: …"), and listing or calling tools fails with a JSON-RPC error containing the problem's message. Run `dotnet aronia login` or `dotnet aronia login --agent`, or set `ARONIA_TOKEN`.
- **A token is refused at `/mcp`.** Tokens do not cross between the two APIs. A token issued for the Authoring API is refused at `/mcp`, and one issued for `/mcp` is refused by the Authoring API. Sign in through the MCP client's OAuth flow instead.
- **A session answers `404`.** A client whose session ended starts a new one. Sessions are stateful and kept in memory, so run the host that serves `/mcp` as one replica or route each MCP session to the same replica with session affinity. See [One replica, or session affinity](/docs/ref/mcp-tools#one-replica-or-session-affinity).

## Check that it worked

1. Start your client and list the server's tools. You should see the shared tools (`whoami`, `describe_schema`, `preview_link`, and the catalog tools) with their arguments.
2. Call `whoami`. It returns who the agent is signed in as, its scopes and permissions, the environment, and where writes will go (`writesGoTo`). On the remote server it also returns `may` (`write`, `publish`, `delete`).
3. Call `describe_schema` to read your content model.
4. If you connected the stdio server, confirm that the stdio-only tools (`upload_asset`, `schema_status`, `schema_plan`, `codegen`) appear. The remote server does not list them.

To see every tool, its arguments, and its required permission, read [MCP tools](/docs/ref/mcp-tools). To add a tool of your own, see [Add an MCP tool](/docs/how-to/add-an-mcp-tool). For the rules that constrain agent writes, read [Agents](/docs/topics/agents).

Source: https://getaronia.com/docs/how-to/connect-an-mcp-client
