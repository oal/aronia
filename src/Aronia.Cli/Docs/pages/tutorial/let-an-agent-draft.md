# Let an agent draft

Ask a coding agent to revise a post and see the edit land in an isolated changeset.

> **At a glance**
>
> Coding agents use the same operations as human editors, with guardrails enforced by the domain core across the CLI, MCP, and admin UI.
>
> - `aronia new` wires `.mcp.json` and, by default, the agent files (`AGENTS.md`, `CLAUDE.md` and the skill in `.claude/skills/aronia` and `.agents/skills/aronia`) in [what the template set up](/docs/tutorial/let-an-agent-draft#what-the-template-set-up). When an agent runs the CLI, Aronia detects the agent environment and switches to an agent token ([Agents](/docs/topics/agents)).
> - You can [ask for a revision](/docs/tutorial/let-an-agent-draft#ask-for-a-revision) in plain language or simulate an agent with `ARONIA_AGENT=1`, then, in JSON output (piped, or with `--json`), check `meta.changeset` to see where the draft landed.
> - Under the [Guardrails](/docs/tutorial/let-an-agent-draft#guardrails), agents write to an isolated changeset by default, must confirm destructive operations, any change to published content, and external calls with a dry-run token, and when publishing requires human approval (the default in production for agent clients), must request a review and may publish only after a person approves.

AI agents use the same operations as human editors, with their own guardrails. By default, an agent's writes go into an isolated [changeset](/docs/topics/changesets) instead of touching the live site; naming a changeset, passing `--shared`, or setting a write target with `aronia cs use` takes precedence.

## What the template set up

`aronia new` always writes `.mcp.json` to connect coding agents to the host's MCP server. With the default `--skill true`, it also wrote `AGENTS.md`, `CLAUDE.md` and the Aronia skill in `.claude/skills/aronia` and `.agents/skills/aronia`, documenting the CLI, rules, and your project's content types. [Agents](/docs/topics/agents) explains what each file is for and how to connect. The files need no editing.

> **Note: The first MCP connection still opens a browser**
>
> The first MCP connection still needs the browser sign-in. Agents that read skills find the Aronia skill in `.claude/skills/aronia` or `.agents/skills/aronia`; every agent can read `AGENTS.md`, use `.mcp.json` or run the CLI.

When an agent runs the CLI, Aronia detects the agent environment and authenticates with an **agent token** instead of your personal token. [Agents](/docs/topics/agents) and the [MCP tools reference](/docs/ref/mcp-tools) cover how an agent is detected and which token it uses.

## Ask for a revision

Ask your coding agent for an edit in plain language:

> Rewrite the hello post's text so it explains what this site is for.

The agent locates the post, reads its fields, and writes the revision:

```sh
dotnet aronia find post --q hello
dotnet aronia get <id> --select heading,body
dotnet aronia set <id> body=@draft.md
```

`get` reads the agent's own changeset for a post it has changed, so reading again shows the new text. `--shared` shows the shared draft instead.

In JSON output (piped, or with `--json`), `meta.changeset` holds the changeset ID. On a terminal, the first line ends with `→ changeset <name> (<id>)`, followed by one line per changed field. Reload the front end. The live post has not changed, because nothing has been published yet.

If you don't have an agent handy, you can simulate one yourself:

```sh
ARONIA_AGENT=1 dotnet aronia set <id> heading="Hello again"
```

## Guardrails

The changeset default and the approval gate live in the domain core, so they apply the same way across the CLI, MCP, and admin UI:

- Agents write to an isolated changeset by default, not the shared draft or the live site, unless a changeset or `--shared` is named or `aronia cs use` has set a write target.
- Publish, destructive, and external calls go through a dry run first. The core refuses an agent call that changes published state, destroys, or reaches outside without the dry run's confirmation token.
- A publish-effect call recorded in a changeset or that changes nothing issues no confirm token and runs without one.
- Abandoning a changeset needs a token from everyone. Ordinary draft writes need no token.
- Whenever publishing requires human approval (the default in production for agent clients), the agent must first request a review and wait for a person's approval before it can publish.

In the [final part](/docs/tutorial/review-and-publish), you will inspect the agent's changeset, preview it on the site, and publish it.

Source: https://getaronia.com/docs/tutorial/let-an-agent-draft
