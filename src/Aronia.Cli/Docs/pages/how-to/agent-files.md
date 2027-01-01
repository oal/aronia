# Add agent files to an existing project

Write or update the Aronia skill, the AGENTS.md block, and CLAUDE.md in an existing project, keep local edits, and check the files.

> **At a glance**
>
> `dotnet aronia skill install` adds the Aronia skill and `AGENTS.md` block to an existing project, from the running host's operation catalog and your schema.
>
> - Run it from the folder with `aronia.json` while the host is running ([Run the command](/docs/how-to/agent-files#run-the-command)).
> - It writes the skill to `.claude/skills/aronia` and `.agents/skills/aronia`, the block to `AGENTS.md`, and `@AGENTS.md` to a missing `CLAUDE.md` ([What it writes](/docs/how-to/agent-files#what-it-writes)).
> - Add `@AGENTS.md` to an existing `CLAUDE.md` yourself, and pass `--force` to overwrite local edits in a skill copy or the block ([Keep your own text and edits](/docs/how-to/agent-files#keep-your-own-text-and-edits)).
> - Check the files with `dotnet aronia doctor`; `dotnet aronia dev` keeps existing ones current ([Check the files](/docs/how-to/agent-files#check-the-files)).

`aronia new` writes the agent files for a new project ([Agents](/docs/topics/agents)). In an existing project, `dotnet aronia skill install` writes or updates them.

## Run the command

You need version `0.1.0-preview.28` or later. An older CLI writes only `.claude/skills/aronia`, so [upgrade the project](/docs/how-to/upgrading) first.

Start the host with `dotnet aronia dev` or `aspire run`. In a second terminal, run this from the folder with `aronia.json`:

```sh
dotnet aronia skill install
```

## What it writes

- `SKILL.md` and `reference.md` in `.claude/skills/aronia` and `.agents/skills/aronia`, from the host's operation catalog and your schema.
- The Aronia block in `AGENTS.md`, between `<!-- aronia:begin … -->` and `<!-- aronia:end -->`. It creates a missing `AGENTS.md`, appends a missing block, replaces a stale block, and keeps text outside it.
- `CLAUDE.md` with `@AGENTS.md` when missing. It never rewrites an existing `CLAUDE.md`, and warns if it does not import `AGENTS.md`.

## Keep your own text and edits

If `CLAUDE.md` exists, add `@AGENTS.md` yourself.

If a skill copy or the block has local edits, the command changes nothing. Move edits in `AGENTS.md` outside the block, or pass `--force` to overwrite them.

If `aronia.json` is in a subfolder of a git repository, the command prints two `skill install --out` commands for the root's skill folders. Run both, then copy the Aronia block from the project's `AGENTS.md` to the root's. It never writes to the repository root itself.

## Check the files

`dotnet aronia doctor` warns about stale or edited skill copies and blocks, and when a user-folder copy hides the project's.

While it runs, `dotnet aronia dev` updates stale skill copies and a stale `AGENTS.md` block. It leaves files with local edits alone and creates no missing files.

See [`aronia skill install`](/docs/ref/cli#aronia-skill-install) for every option.

Source: https://getaronia.com/docs/how-to/agent-files
