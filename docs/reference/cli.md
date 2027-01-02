# aronia CLI reference

Generated from the CLI's command tree; `ARONIA_UPDATE_SNAPSHOTS=1 dotnet test tests/Aronia.Cli.IntegrationTests` regenerates it, and a test fails while it is stale. The output contract, exit codes and confirmation rules are in [08 Agents](../spec/08-agents.md#cli).

Options on every command: `--json` (Write one line of JSON (the default when stdout isn't a terminal).), `--jsonl` (Write one line of JSON per result.), `--text` (Write readable text, even when piped.), `--env` (The environment from aronia.json to talk to (or a host URL). Default: ARONIA_ENV, else local, else the only one.), `--help` (Show help and usage information), `--version` (Show version information).

## `aronia apply <plan>`

Apply a plan file (plans.apply): its steps upsert into one changeset by deterministic id, published when the plan says so. A dry run is the real run rolled back; large plans apply as a run, followed to the end. With --check, check the plan without applying it (no transaction or dry-run limit; the host's check step cap applies, no uploads); with --empty it checks it against an empty database.

| Option | Description |
|---|---|
| `--files` `<dir>` | Look up the files the plan's $asset and $blob values name in this folder instead of the plan's folder (the same rules hold inside it: no absolute paths, '..' or links out). $markdown and $html files stay relative to the plan's folder. |
| `--skip-refused-files` | When the host refuses some of the plan's files, leave them out of optional fields and reference lists, with a warning naming the step, field and file, instead of refusing the plan. A refused file in a required field, a new asset's own file, or one inside rich text still refuses the plan. |
| `--no-wait` | Return the run (202) instead of following it to its end. |
| `--no-publish` | Keep the plan's changeset open instead of publishing it (the plan's publish: false), for example where publishing needs a person's approval: request a review of it then. |
| `--title` `<text>` | Name the plan's new changeset this instead of the plan's changeset.title: say what changed since the plan was last applied. An open changeset the plan writes into (changeset.id) keeps its title. |
| `--description` `<text>` | Describe the plan's new changeset with this instead of the plan's changeset.description. |
| `--check` | Check the plan without applying it (plans.check): report every problem from the plan and the model (unknown types, fields, values, components, rich text, keys and references) with its step and field, and say what was not checked. Nothing is uploaded, written or published; there is no transaction or dry-run limit (the host's Aronia:Plans:CheckStepLimit caps steps, 50,000 by default). Exits 5 when it finds problems. |
| `--empty` | Check the plan as if the database had no entries (plans.check with empty: true), as a seed is applied after aronia reset: stored entries, changesets, changes and drafts are ignored, and every key and id must come from the plan itself. Needs --check. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia checkpoint <ref>`

Save a checkpoint of an entry's draft in the current write target (drafts.checkpoint): a copy in its history that restore-version can bring back.

| Option | Description |
|---|---|
| `--note`, `-m` `<text>` | A note for the history. |
| `--locale`, `-l` `<locale>` | The locale to read or write. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia clients`

Registered OAuth clients: service clients for CI and services (client credentials), and MCP hosts that registered themselves.

Subcommands: `create`, `delete`, `ls`, `rotate-secret`.

## `aronia clients create <name>`

Register a service client for CI or a service (clients.create): it gets tokens with the client credentials grant. The secret is shown once.

| Option | Description |
|---|---|
| `--role` `<role>` | A role its tokens act with (repeat it): aronia roles lists them. Required. |
| `--scope` `<scope>` | A scope its tokens may carry (repeat it). Default content:read and content:write. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia clients delete <client>`

Remove a registered client (clients.delete): its tokens (or, for a registered MCP host, its connections) are revoked.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia clients ls`

List the registered OAuth clients (clients.list; needs tokens.manage).

| Option | Description |
|---|---|
| `--kind` `<kind>` | dynamic (MCP hosts that registered themselves) or service (CI and services). |

## `aronia clients rotate-secret <client>`

Give a service client a new secret (clients.rotateSecret): the old one, and the tokens issued with it, stop working at once.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia codegen`

Generate aronia.gen.ts (types, the Schema interface, the runtime schema) from the schema manifest, and GraphQL's introspection and trusted documents.

| Option | Description |
|---|---|
| `--manifest`, `-m` `<file>` | The schema manifest (aronia.schema.json). Default: the model project's manifest from aronia.json. |
| `--from` `<environment\|url>` | Read the manifest from a running host instead: an environment name from aronia.json, or the host's base URL. |
| `--out`, `-o` `<file>` | Where to write the module. Default: codegen.output from aronia.json, else src/aronia.gen.ts. |
| `--watch`, `-w` | Regenerate whenever the manifest file changes. |
| `--check` | Write nothing; fail with exit code 5 when the module is out of date (for CI). |
| `--graphql` | Also write aronia.introspection.gen.ts beside the module: the GraphQL schema's introspection for gql.tada (on with codegen.graphql in aronia.json). |
| `--graphql-documents` `<glob>` | Extract the GraphQL documents in these files (a glob; repeat it) as trusted documents: writes aronia.documents.gen.ts (the client's) and aronia.documents.json (aronia graphql register's) beside the module. Default: codegen.graphql.documents in aronia.json. |

## `aronia comments`

Comments people left on entries: read them, answer them, and mark them fixed in the changeset that holds the change.

Subcommands: `add`, `delete`, `fixed`, `list`, `reopen`, `reply`, `resolve`.

## `aronia comments add <entry> <text>`

Comment on an entry, a field of it, or words in a field (comments.create). It changes nothing in the entry.

| Option | Description |
|---|---|
| `--locale`, `-l` `<locale>` | The language it is about. |
| `--path` `<path>` | The field it is about, components by key: sections[k:7Hq2].headline. |
| `--quote` `<text>` | The words in the field it is about. |
| `--before` `<text>` | A little of the text right before the quote, to tell equal quotes apart. |
| `--after` `<text>` | A little of the text right after the quote. |
| `--changeset`, `-c` `<id>` | The changeset to read the entry in, which one that exists only there needs. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia comments delete <comment>`

Delete a comment with its replies, or one reply (comments.delete): yours, or anyone's with users.manage. An agent confirms it first.

| Option | Description |
|---|---|
| `--reply` `<id>` | Delete only this reply of it. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia comments fixed <comment>`

Mark a comment as fixed in a changeset (comments.markFixed). Publishing the changeset resolves it.

| Option | Description |
|---|---|
| `--changeset`, `-c` `<id>` | The changeset that holds the fix (default: the current target; for an agent, its own changeset). |
| `--reply`, `-m` `<text>` | An answer to write with it. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia comments list [ids…]`

List comments (comments.list), open ones unless --state says otherwise, each with its entry, field, quoted words and replies.

| Option | Description |
|---|---|
| `--site` `<site>` | Only comments on this site's entries, and on shared ones. |
| `--entry` `<id>` | Only comments on this entry (repeat it for several, at most 200). |
| `--state` `<state>` | open (the default), resolved or all. |
| `--fixed-in` `<id>` | Only comments marked as fixed in this changeset. |
| `--changeset`, `-c` `<id>` | Compare the text with this changeset's drafts, and take in the entries that exist only in it. |
| `--limit` `<n>` | How many per page (1 to 100, default 50). |
| `--cursor` `<cursor>` | The next page: next of the previous one. |

## `aronia comments reopen <comment>`

Open a resolved comment again, or take away the mark that it is fixed (comments.reopen). For people, not agents.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia comments reply <comment> <text>`

Answer a comment (comments.reply), which stays open or resolved as it is.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia comments resolve <comment>`

Resolve a comment (comments.resolve): nothing more is to be done. For people, not agents.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia connections`

Connections: the apps you signed in to this Aronia with (MCP hosts, the CLI). List and revoke them.

Subcommands: `ls`, `revoke`.

## `aronia connections ls`

List your connections: the apps (MCP hosts, this CLI's sign-ins) you consented to, their scopes and last use (connections.list).

| Option | Description |
|---|---|
| `--all` | Everyone's connections (needs tokens.manage). |
| `--ended` | Revoked and expired connections too. |
| `--limit` `<n>` | At most this many (default 50). |
| `--after` `<id>` | The next page: the 'next' of the previous one. |

## `aronia connections revoke <id>`

Revoke a connection (connections.revoke): its tokens, and the tokens made with them, stop working, and the app asks for consent again next time.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia create <type> [field=value…]`

Create an entry (entries.create) in the current write target.

| Option | Description |
|---|---|
| `--site` `<site>` | The site, for a type that belongs to one (default: the only site). |
| `--parent` `<ref>` | The tree parent's id, for a tree page. |
| `--after` `<ref>` | Place the page after this sibling (in a changeset; by default after the siblings as the changeset leaves them). |
| `--before` `<ref>` | Place the page before this sibling (in a changeset). |
| `--locale`, `-l` `<locale>` | The locale to read or write. |
| `--markdown` | Read rich-text values as Markdown even when they look like JSON. |
| `--html` | Read rich-text values as HTML even when they look like JSON. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia cs`

Changesets: planned, reviewable changes published together.

Subcommands: `abandon`, `add`, `approve`, `diff`, `ls`, `new`, `preview`, `publish`, `reject`, `review`, `schedule`, `show`, `unschedule`, `use`, `validate`.

## `aronia cs abandon [changeset]`

Abandon a changeset (changesets.abandon): its drafts are discarded and the entries created in it removed, for good. Confirmed first; clears the write target when it was this changeset.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia cs add <ref> [changeset]`

Add an entry to a changeset (changesets.addEntry): its parts are forked into it.

| Option | Description |
|---|---|
| `--from` `<shared\|published>` | Fork from shared (the shared draft, the default) or published. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia cs approve [changeset]`

Open a changeset's approval page in the browser, where a person approves it with their passkey. The CLI itself can't approve: approving needs a person's step-up in a browser session.

| Option | Description |
|---|---|
| `--no-browser` | Print the approval page's address instead of opening it. |

## `aronia cs diff [changeset]`

What publishing a changeset would change, per field and component (changesets.diff): the first page of entries, or every page with --all. As text, each changed field as before → after per locale, references by title.

| Option | Description |
|---|---|
| `--limit` `<n>` | How many entries per page (1 to 500; the server's default is 50). |
| `--cursor` `<cursor>` | The next page: the next of the page before. |
| `--all` | Read every page and print them as one result. |

## `aronia cs ls`

List the changesets still under way (changesets.list with finished=false): not published or abandoned, most recently updated first. --all lists every one, --state one state, --site those touching one site.

| Option | Description |
|---|---|
| `--state` `<state>` | Only changesets in this state (open, in_review, approved, scheduled, publishing, published, failed, abandoned). |
| `--all` | Every changeset, published and abandoned ones too. |
| `--limit` `<n>` | How many. |
| `--site` `<site>` | Only changesets that touch an entry of this site (shared entries belong to none). |

## `aronia cs new <title>`

Create a changeset (changesets.create).

| Option | Description |
|---|---|
| `--description` `<text>` | A longer description. |
| `--use` | Make it this project's write target (as cs use does). |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia cs preview [changeset…]`

A preview link for changesets (preview.createToken): a preview token, and the link to open when the site has a preview address on the host (Aronia:Sites:{site}:PreviewUrl, else its origin).

| Option | Description |
|---|---|
| `--site` `<site>` | The site (default: the only one). |
| `--no-shared` | Leave the shared drafts out (preview the changesets over published content only). |

## `aronia cs publish [changeset]`

Publish a changeset (changesets.publish): every change in one transaction. Confirmed first; clears the write target when it was this changeset.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia cs reject [changeset]`

Send a changeset under review back to open with a comment (changesets.reject).

| Option | Description |
|---|---|
| `--comment` `<text>` | Why: what to change. Required. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia cs review [changeset]`

Ask for a review (changesets.requestReview): validated, a checkpoint kept of each draft, then in_review; prints the approval page a person approves on.

| Option | Description |
|---|---|
| `--comment` `<text>` | A note for the reviewer. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia cs schedule [changeset]`

Schedule a changeset to publish at a time (changesets.schedule). Confirmed first.

| Option | Description |
|---|---|
| `--at` `<time>` | When to publish it: an ISO 8601 time, such as 2027-03-01T09:00:00Z (without an offset, your local time). Required. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia cs show [changeset]`

Show a changeset (changesets.get): its state, entries and structural changes.

## `aronia cs unschedule [changeset]`

Take a scheduled changeset off the schedule (changesets.unschedule).

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia cs use <changeset>`

Set this project's write target in the environment: a changeset, shared, or none. Remembered per project and environment, outside the repository.

## `aronia cs validate [changeset]`

Validate a changeset as publishing it would (changesets.validate), without publishing: lists every problem publishing would raise.

## `aronia delete <ref>`

Delete an entry (entries.delete): it leaves the site and can be restored. Confirmed first.

| Option | Description |
|---|---|
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia dev`

Run the project locally without Aspire: Postgres in a container (persistent volume; none for a project with SQLite storage), the host under dotnet watch, the seed when the database is empty, codegen --watch and the front-end dev server. Ctrl+C stops everything and waits until it has; a second Ctrl+C ends at once.

| Option | Description |
|---|---|
| `--no-web` | Don't start the front end. |
| `--no-seed` | Don't apply the seed plan when the host is ready (an empty database stays empty). |
| `--reset` | Start from an empty database (losing all content, local users, passkeys and API tokens; uploaded files stay), then seed as usual unless --no-seed. On a terminal it asks first; elsewhere it stops with what will be lost and needs --confirm with the token a first call returns. |
| `--dry-run` | With --reset: show what will be lost and get a confirm token without changing or starting anything. |
| `--confirm` `<token>` | The confirm token from a --dry-run (or a first --reset call) of the same command; a reset needs one when not asked on a terminal. |
| `--pg-port` `<port>` | The port Postgres listens on, on 127.0.0.1 (default: dev.pgPort in aronia.json, else 55432). Unused with SQLite storage. |
| `--stop-on-stdin-end` | Stop as after Ctrl+C when standard input ends, for a program that starts dev and holds the other end: dev then stops when that program closes it or dies. What arrives on the input is ignored, and dev asks no questions. |

## `aronia discard <ref>`

Throw away an entry's draft in the current write target (drafts.discard): it is kept as a checkpoint first, so aronia restore-version brings it back. An agent confirms it first.

| Option | Description |
|---|---|
| `--locale`, `-l` `<locale>` | Only this part: a locale, or invariant (default: every part with a draft). |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia docs`

The Aronia documentation bundled with this CLI: list, search and read pages offline, without a host or sign-in.

Subcommands: `ls`, `read`, `search`.

## `aronia docs ls [prefix]`

List the bundled docs pages: path, title and summary.

## `aronia docs read <page>`

Read a bundled docs page, or one section with its subsections. Prints readable Markdown on a terminal or with --text, and one line of JSON when piped (or with --json).

| Option | Description |
|---|---|
| `--frontend` `<name>` | Which front-end variants to show: razor, astro, tanstack or all. Default: the project's front end when aronia.json is found, else all. |
| `--outline` | List the headings with their anchors and sizes instead of the page's text, for large pages. |

## `aronia docs search [words…]`

Search the bundled docs by section (split at headings, not inside code fences). A section's page title, summary, heading and ancestor headings count toward matching, title and heading matches weigh more than body matches, and pages matching more words rank first.

| Option | Description |
|---|---|
| `--limit` `<n>` | At most this many results (8 by default). |

## `aronia doctor`

Check the setup: CLI and server versions, each environment's reachability and sign-in, the schema, the manifest and aronia.gen.ts, the skill, event consumers' lag, the scheduler, the Query API, preview URLs and stored redirects. Each finding has a severity and a fix.

## `aronia duplicate <ref>`

Copy an entry into a new draft entry (entries.duplicate): every locale, a page with a fresh slug ({slug}-copy, -copy-2, …), after the original in a changeset. Nothing is published.

| Option | Description |
|---|---|
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia env`

The database's environment: its identity, and adopting a restored copy (restored mode keeps jobs, webhooks and outbound integrations off until then).

Subcommands: `adopt`, `status`.

## `aronia env adopt`

Make a database restored from another environment this one's (environment.adopt): a new identity and outbound work on; outside production the restored API webhooks are disabled, unsent deliveries dropped, queued job runs failed, recovery requests cleared and the copy's credentials revoked (but the token making the call), confirmed with the token from a dry run.

| Option | Description |
|---|---|
| `--keep-credentials` | Keep the tokens, connections, sessions, service client secrets and unused invitation and recovery links that came with the copy (outside production they are revoked, all but the token making this call, and the links expire). |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia env status`

The database's environment identity beside the host's, and whether it runs in restored mode (system.status).

## `aronia events`

The event log, newest first, a page at a time (events.list): what happened on the host, who did it, when and its payload. Filter by type, actor, client, entry, changeset or since a time.

| Option | Description |
|---|---|
| `--type` `<type>` | An event type, prefix.* or * (for example entry.published, entry.* or *). |
| `--actor` `<id>` | An actor's id, or me for the signed-in actor. |
| `--client` `<name>` | The client the event came through, such as aronia-assistant. |
| `--entry` `<id>` | Only events naming this entry. |
| `--changeset`, `-c` `<id>` | Only events naming this changeset. |
| `--since` `<time>` | Only events at this time or later (ISO 8601, such as 2026-01-01T00:00:00Z). |
| `--limit` `<n>` | How many per page (1 to 100, default 20). |
| `--cursor` `<cursor>` | The next page: the next of the page before. |

## `aronia export [ref…]`

Export entries as a plan folder (plan.yaml, and published assets' files in files/): name entries by id, path or URL; each becomes a step that creates it by id with its visibility and its fields per locale, ready for aronia apply in any environment (a plan with a visibility needs the permission content.visibility there). With --into, write them into an existing plan instead.

| Option | Description |
|---|---|
| `--type` `<type>` | Export every entry of this type (repeat it). |
| `--site` `<site>` | Only entries of this site. |
| `--with-refs` | Add the entries the exported ones reference, and theirs. |
| `--published-at` | Give each published entry's create step the time it was first published (publishedAt), so applying the plan elsewhere keeps it (that needs the permission content.backdate there). With --into, steps that give one keep it either way. |
| `--out`, `-o` `<dir>` | The folder to write the plan into (plan.yaml). |
| `--into` `<plan>` | Write the entries into this plan (a seed written with keys) instead: its steps keep their keys, references to its entries are $key, rich text is Markdown (in the plan's own text files where it names them), new entries are added with a key and deleted ones removed. |

## `aronia find [type]`

Find entries (entries.find): by type, site, parent page, words, status, locale, editor and media type, newest first or sorted, a page at a time (meta.next).

| Option | Description |
|---|---|
| `--q`, `-q` `<text>` | Words to find: all of them in the title, in any order and as parts of words, or in the searchable text as aronia search finds them. |
| `--site` `<site>` | Only entries of this site. |
| `--parent` `<id>` | Only the pages right under this page (its id), published or not. |
| `--locale`, `-l` `<locale>` | Only entries in this locale, each summarized in it. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--deleted` | Find deleted entries (to restore one). |
| `--status` `<status>` | Only entries with this status (in --locale when given): draft, published, changed, scheduled or deleted. |
| `--edited-by` `<actor>` | Only entries a part of which this actor last wrote: me, or an actor's id. |
| `--media-type` `<type>` | Only assets whose file has this media type (image/png, or image/* for any image). |
| `--sort` `<key>` | createdAt, updatedAt (the last edit) or title (in the language's alphabet); a leading - for descending (default -createdAt). |
| `--limit` `<n>` | How many per page (1 to 100, default 20). |
| `--cursor` `<cursor>` | The next page: meta.next of the previous one. |
| `--select`, `-s` `<fields>` | Only these fields in each summary (comma-separated), or * for all, as entries.get returns them. |
| `--full` | Return long rich-text fields whole in JSON output (they are shortened to a preview otherwise). |

## `aronia get <ref>`

Read an entry as the Authoring API sees it (entries.get): the shared draft over what is published, or the view of a changeset that changes the entry (--changeset, else the current target, else an agent's own changeset). A path or URL finds published pages only.

| Option | Description |
|---|---|
| `--locale`, `-l` `<locale>` | The locale to read or write. |
| `--version` `<id>` | Read a published version (the same as ref@version). |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Read the shared draft's view, even when the current target is a changeset or an agent runs the CLI. |
| `--path` `<field>` | Return one field's value only (a field, or a path such as seo.title). |
| `--select`, `-s` `<fields>` | Only these fields (comma-separated), returned whole, to keep the response small. |
| `--full` | Return long rich-text fields whole in JSON output (they are shortened to a preview otherwise). |

## `aronia graphql`

GraphQL's trusted documents: register the front end's documents with the host, and list them.

Subcommands: `ls`, `register`.

## `aronia graphql ls`

List the trusted documents, newest first, each checked against the schema the host serves now (graphql.listDocuments): one a schema change broke shows invalid.

| Option | Description |
|---|---|
| `--with-text` | Include each document's text. |
| `--limit` `<n>` | At most this many (default 50). |
| `--after` `<cursor>` | The next page: the 'next' of the previous one. |

## `aronia graphql register [manifest]`

Register trusted documents with the host (graphql.registerDocuments): each is checked against its schema and stored by the SHA-256 of its text; registering one again changes nothing.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia handlers`

Event handlers, the site's own code reacting to events: list them, their failures, replay parked events, skip a blocking one, forget a removed one.

Subcommands: `failures`, `forget`, `ls`, `replay`, `skip`.

## `aronia handlers failures [handler]`

The events handlers failed on: parked (the handler moved on), retrying (it waits) or waiting to be replayed, with the error (handlers.failures).

| Option | Description |
|---|---|
| `--state` | Only failures in this state: parked, retrying or replay. |

## `aronia handlers forget <handler>`

Remove the cursor and parked events of an event handler that is no longer declared (handlers.forget).

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia handlers ls`

List the event handlers: events, cursor and lag, parked events, the event one waits on, and handlers no longer declared (handlers.list).

## `aronia handlers replay <handler>`

Replay a handler's parked events (one, or all): the worker handles them again before the events at its cursor (handlers.replay).

| Option | Description |
|---|---|
| `--event` | The parked event to replay (its id); every parked event of the handler when left out. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia handlers skip <handler>`

Move a handler past the event it waits on, one it keeps failing on (a blocking handler's above all) or waits for another operation on; the event is parked, so it can still be replayed. Confirmed with the token from a dry run (handlers.skip).

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia history <ref> [version]`

An entry's history (entries.versions), newest first: published versions and draft checkpoints (saves, the autosave history) with who and when. With a version, read that one (entries.getVersion). An entry that exists only in the current target's changeset, or an agent's own, is found there.

| Option | Description |
|---|---|
| `--locale`, `-l` `<locale>` | Only one part's versions: invariant, or a locale. |
| `--kind` `<kind>` | published or checkpoint (both when left out). |
| `--changeset`, `-c` `<id>` | Only the checkpoints of this changeset's drafts. |
| `--shared` | Don't look in the current target or an agent's own changeset for an entry that exists only there. |
| `--limit` `<n>` | How many per page (1 to 100, default 20). |
| `--cursor` `<cursor>` | The next page: meta.next of the previous one. |

## `aronia jobs`

Declared jobs: list them, show one, run one by hand.

Subcommands: `ls`, `run`, `show`.

## `aronia jobs ls`

List the declared jobs: schedule, whether destructive, the next run and the latest (jobs.list).

## `aronia jobs run <name>`

Queue a run of a job now and follow it to its end (jobs.run, then jobs.getRun); a worker runs it.

| Option | Description |
|---|---|
| `--allow-destructive` | Run a destructive job (one that removes data). Nothing else implies it. |
| `--input` | The run's input, for a job with input: JSON inline, @file.json or - for stdin, checked against the schema aronia jobs show prints. |
| `--no-wait` | Return the run (202) instead of following it to its end. |

## `aronia jobs show <name>`

A job and its recent runs (jobs.get).

## `aronia locale`

Work with an entry's locales.

Subcommands: `add`.

## `aronia locale add <ref> <locale>`

Add a variant in a locale (entries.addLocale).

| Option | Description |
|---|---|
| `--from` `<locale>` | Start from this locale's values. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia login`

Sign in to an environment. With a personal access token (--token); in a development environment over loopback, as the local developer (POST /auth/local); elsewhere through the browser (OAuth with PKCE on a loopback redirect, as the host's first-party CLI client), or with a code entered on another device (--device); the tokens are refreshed when they expire. On a development host over loopback, other commands sign in as the local developer by themselves when no token is stored, or when the stored one isn't valid there (a token from an earlier project on the same URL).

| Option | Description |
|---|---|
| `--token` `<token>` | Sign in with a personal access token (aru_…) instead; - reads it from stdin. |
| `--agent` | Store the token as the one coding agents use (aronia mcp, or the CLI run by an agent). With a browser sign-in, the agent's token is minted with it. |
| `--browser` | Sign in through the browser even where the local developer identity would do (a development host on loopback). |
| `--no-browser` | Don't open a browser: print the sign-in URL to open yourself (a headless machine that can still reach this one's loopback). |
| `--timeout` `<seconds>` | How long to wait for the browser, in seconds (default 300). |
| `--admin` | With a browser sign-in, also ask for the admin scope (users, roles, tokens, webhooks; as far as your roles allow). |
| `--device` | Sign in with a code you enter on another device (the device flow), for a machine without a browser. Used on its own when no browser can be opened. |

## `aronia logout`

Sign out of an environment: revoke the stored tokens on the host (when it can be reached) and forget them. A browser sign-in's connection is revoked, with the agent token it minted.

| Option | Description |
|---|---|
| `--agent` | Only the agents' token. |

## `aronia mcp`

Serve the MCP tools over stdio for coding agents (find, read and update entries, changesets, preview links, schema status, codegen), calling the environment's Authoring API with the agent's token.

## `aronia move <ref>`

Move a tree page (entries.move): to another parent, and/or among its siblings. Its URLs follow, and the old ones redirect.

| Option | Description |
|---|---|
| `--parent` `<ref>` | The new tree parent's id. |
| `--root` | Make it a root page. |
| `--after` `<ref>` | Place it after this sibling. |
| `--before` `<ref>` | Place it before this sibling. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia new [name]`

Create a new Aronia project from the template. Installs the template into a private folder of this CLI, runs dotnet new aronia with every choice explicit, and restores the project's tools. On a terminal it asks for the missing choices; elsewhere pass the name, --frontend and --storage, or --yes.

| Option | Description |
|---|---|
| `--frontend` `<name>` | The front end: tanstack, astro, razor, none. Default: tanstack. |
| `--storage` `<name>` | Where the content is kept: postgres, sqlite. Default: postgres. |
| `--starter` `<name>` | What the project starts with: minimal, blog. Default: minimal. |
| `--skill` `<true\|false>` | Add files for coding agents (AGENTS.md, CLAUDE.md and the Aronia skill): true or false. Default: true. |
| `--cms-port` `<port>` | The CMS host's local port, 1 to 65535. Default: 5180. |
| `--web-port` `<port>` | The front end's local port, 1 to 65535. Default: 5181. Unused with razor or none. |
| `--output`, `-o` `<dir>` | The folder to create the project in. Default: a folder named after the project, in the working directory. |
| `--yes`, `-y` | Take the template's defaults for every choice but the name, and ask no questions. |

## `aronia op <name> [property=value…]`

Run any operation in the host's catalog by name, with its input as JSON or property=value arguments.

| Option | Description |
|---|---|
| `--input`, `-i` `<json>` | The whole input as JSON: inline, @file, or - for stdin. property=value arguments go on top. |
| `--output`, `-o` `<path>` | Save the file to this path, for an operation that answers with a file (uploads.file). It replaces a file that is there. Without it, the file goes to standard output, which must be redirected. |
| `--no-wait` | Return the run (202) instead of following it to its end. |
| `--full` | Return long rich-text fields whole in JSON output (they are shortened to a preview otherwise). |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia ops [name]`

List the host's operations (GET /operations) with their effect and summary, or describe one.

## `aronia publish <ref>`

Publish an entry's shared draft (entries.publish), or some locales of it, alone or with other entries. Confirmed first.

| Option | Description |
|---|---|
| `--locale`, `-l` `<locale>` | Only these locales' variants (repeat it for several). |
| `--with` `<entry>` | Another entry whose shared draft goes live in the same transaction (repeat it for several): all of them go live or none does. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia redirects`

A site's redirects: list them, and check where an address leads. Create one with aronia create redirect.

Subcommands: `check`, `ls`.

## `aronia redirects check <address>`

Where an address leads on the published site (redirects.check): each redirect on the way, and whether it ends at a page, another site, a loop, something gone or nothing.

| Option | Description |
|---|---|
| `--site` `<site>` | The site (default: the only site, or the one a full URL's host names). |
| `--locale`, `-l` `<locale>` | The locale a path is in, on a site with a host per locale. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |

## `aronia redirects ls`

List a site's redirects (redirects.list): those people made, by address, then those moved pages left, a page at a time (meta.next).

| Option | Description |
|---|---|
| `--site` `<site>` | The site (default: the only site). |
| `--q`, `-q` `<text>` | Text to look for in the address, and in the title and URL of what it leads to. |
| `--origin` `<origin>` | Only those people made (manual), or only those moved pages left (moved). |
| `--status` `<status>` | Only redirect entries with this status: draft, published, changed, scheduled or deleted. |
| `--edited-by` `<actor>` | Only redirect entries this actor last wrote: me, or an actor's id. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--limit` `<n>` | How many per page (1 to 100, default 50). |
| `--cursor` `<cursor>` | The next page: meta.next of the previous one. |

## `aronia refs <ref>`

Where an entry is used (entries.whereUsed): the entries that reference it, as the current write target sees them (published, the shared drafts, the target changeset's drafts, and an unpublished part's last published version where its draft doesn't change the field).

| Option | Description |
|---|---|
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Read the shared draft's view, even when the current target is a changeset or an agent runs the CLI. |

## `aronia reset`

Delete all content in a development or test environment (system.reset) and apply the seed plan again. The seed plan is read and checked against an empty database first (plans.check with empty: true), so a missing or invalid seed deletes nothing; --no-seed skips it. Users and tokens stay. Refused in staging and production. Confirmed first.

| Option | Description |
|---|---|
| `--no-seed` | Leave the database empty instead of reading, checking and applying the seed plan again. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia restore <ref>`

Restore a deleted entry (entries.restore).

| Option | Description |
|---|---|
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia restore-version <ref> <version>`

Write an earlier version's values into a draft in the current write target (entries.restoreVersion). Nothing is published or changed in place.

| Option | Description |
|---|---|
| `--with` `<version>` | The version of the entry's other part (a language's beside the shared fields') to restore in the same write. |
| `--field`, `-f` `<field>` | Only these fields (repeat it for several). |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia roles`

List the roles and their permissions (roles.list): the built-in ones and those in Aronia:Access:Roles. Grant them with aronia users set-roles.

## `aronia schema`

The host's schema: status, plan, approve and apply.

Subcommands: `apply`, `approve`, `plan`, `status`.

## `aronia schema apply`

Apply the schema plan (schema.apply). Destructive steps need --allow-destructive and a confirmation, and outside development an approved plan (--plan).

| Option | Description |
|---|---|
| `--expected-hash` `<hash>` | The manifest hash you reviewed; refused if the code's differs. |
| `--allow-destructive` | Apply destructive steps (prunes) too; outside development the plan must be one a person approved (--plan). |
| `--plan` `<hash>` | The approved plan's hash (from aronia schema plan); implies --allow-destructive. Refused if the plan changed since. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia schema approve`

Open the schema plan's approval page in the browser, where a person approves it with their passkey (outside development, destructive steps apply only as an approved plan). The CLI itself can't approve.

| Option | Description |
|---|---|
| `--no-browser` | Print the approval page's address instead of opening it. |

## `aronia schema plan`

The schema plan (schema.plan): the steps from the applied manifest to the code's, each consumer-safe or breaking, destructive or not.

## `aronia schema status`

Whether the host has applied the code's schema, and what a schema apply would do (schema.get, schema.plan).

## `aronia search <words>`

Search entries' text (entries.search), drafts and unpublished entries included, those whose title matches first, with a snippet of each.

| Option | Description |
|---|---|
| `--type`, `-t` `<type>` | Only entries of these content types (repeat it for several). |
| `--site` `<site>` | Only entries of this site (and shared entries). |
| `--locale`, `-l` `<locale>` | Only this locale's text. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--limit` `<n>` | How many per page (1 to 50, default 20). |
| `--cursor` `<cursor>` | The next page: meta.next of the previous one. |

## `aronia seed`

Apply the project's seed plan (seed in aronia.json, default seed/plan.yaml). It is idempotent: applying it again repairs what drifted. With --if-empty it skips a database that already has any entries.

| Option | Description |
|---|---|
| `--files` `<dir>` | Look up the files the plan's $asset and $blob values name in this folder instead of the plan's folder (the same rules hold inside it: no absolute paths, '..' or links out). $markdown and $html files stay relative to the plan's folder. |
| `--skip-refused-files` | When the host refuses some of the plan's files, leave them out of optional fields and reference lists, with a warning naming the step, field and file, instead of refusing the plan. A refused file in a required field, a new asset's own file, or one inside rich text still refuses the plan. |
| `--no-publish` | Keep the plan's changeset open instead of publishing it (the plan's publish: false), for example where publishing needs a person's approval: request a review of it then. |
| `--title` `<text>` | Name the plan's new changeset this instead of the plan's changeset.title: say what changed since the plan was last applied. An open changeset the plan writes into (changeset.id) keeps its title. |
| `--description` `<text>` | Describe the plan's new changeset with this instead of the plan's changeset.description. |
| `--if-empty` | Apply the seed plan only when the database has no entries (system.hasEntries): skip when it has any, deleted entries included, and print { "seeded": false, "reason": "hasEntries" } in JSON. The AppHost runs the seed with it. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia set <ref> [field=value…]`

Change an entry's fields (entries.update) in the current write target.

| Option | Description |
|---|---|
| `--locale`, `-l` `<locale>` | The locale to read or write. |
| `--markdown` | Read rich-text values as Markdown even when they look like JSON. |
| `--html` | Read rich-text values as HTML even when they look like JSON. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia skill`

The agent skill and AGENTS.md block for coding agents: install or print them.

Subcommands: `install`, `print`.

## `aronia skill install`

Write the agent skill (SKILL.md and reference.md, from the host's catalog and this project's schema) into .claude/skills/aronia and .agents/skills/aronia beside aronia.json, and its block into AGENTS.md there (creating CLAUDE.md with @AGENTS.md when there is none). Without aronia.json, writes the skill into your user folders. Local edits are kept unless --force.

| Option | Description |
|---|---|
| `--user` | Install into your user folders (~/.claude/skills/aronia and ~/.agents/skills/aronia), for every project, and touch no AGENTS.md or CLAUDE.md. |
| `--repo` | Install beside aronia.json, as without it, but fail when there is none. |
| `--out`, `-o` `<dir>` | Write SKILL.md and reference.md into this folder only, instead of the project's skill folders and AGENTS.md. |
| `--force` | Overwrite an installed copy or AGENTS.md block that has local edits. |

## `aronia skill print`

Print the agent files (SKILL.md, reference.md, then the AGENTS.md block), for agents without skill support.

| Option | Description |
|---|---|
| `--agents` | Print only the AGENTS.md block. |

## `aronia sync`

Environment sync: pull content from a source into this environment, or push this environment's changes to another as a changeset.

Subcommands: `files`, `pull`, `push`.

## `aronia sync files`

Fetch every file that still falls through to a sync source into this environment's (--env) blob store now, with sync.fetchFiles, page by page: what a site moved by sync does before its old host stops. Lists what failed and how many are left from every source; run it again to retry them.

| Option | Description |
|---|---|
| `--from` `<env>` | Only files from this source (its name in the host's Aronia:Sync:Sources); every source's when left out. |
| `--dry-run` | Fetch nothing: list what would be fetched and what is here already. |
| `--limit` `<n>` | Files per call (1 to 100, default 100); every page is fetched either way. |

## `aronia sync pull`

Pull content from a source environment into this one (--env) with sync.pull, step by step: the source's change feed from the cursor this environment keeps, into a sync changeset, published at the end (or waiting for approval where publishing needs one). Conflicts are listed.

| Option | Description |
|---|---|
| `--from` `<env>` | The source: its name in the target host's Aronia:Sync:Sources (name it as in aronia.json). Required. |
| `--scrub` | Replace the values of fields marked [PersonalData] (the source scrubs them before they leave). |
| `--theirs` | Take the source's state for entries this environment changed since the last sync (they are left alone as conflicts otherwise). |
| `--reset` | Read the source's change feed from the start (after the source was replaced or restored). |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia sync push`

Push this environment's (--env) changes to another (--to) as a sync changeset there (sync.changes here, sync.push there): applied directly in a development target, waiting for a person's approval everywhere else. Outside development the target must list this environment by name in Aronia:Sync:PushFrom. Files the target lacks are uploaded first.

| Option | Description |
|---|---|
| `--to` `<env>` | The target environment from aronia.json. Required. |
| `--theirs` | Take this environment's state for entries the target changed since the last push. |
| `--reset` | Send this environment's change feed from the start. |

## `aronia token`

Personal access tokens.

Subcommands: `create`, `ls`, `revoke`.

## `aronia token create <name>`

Create a personal access token (tokens.create). The secret is shown once.

| Option | Description |
|---|---|
| `--scope` `<scope>` | A scope (repeat it): content:read, content:write, content:publish, content:delete, schema:apply, admin, statistics:collect, forms:submit, forms:read (also lets the token mark and delete submissions and change recipients). Default: your token's. |
| `--agent` | An agent's token: its untargeted writes go to its per-client changeset. |
| `--client` `<name>` | The client name the token signs in as. |
| `--expires` `<time>` | When it expires (ISO 8601; default 90 days). |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia token ls`

List your tokens (tokens.list). Secrets are never shown.

| Option | Description |
|---|---|
| `--all` | Everyone's tokens (needs tokens.manage). |

## `aronia token revoke <id>`

Revoke a token (tokens.revoke).

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia tree [site]`

A site's page tree as editors see it (sites.tree): depth first, each page with its status; a changeset's moves and new pages with --changeset.

| Option | Description |
|---|---|
| `--root` `<ref>` | Start at this page (default: the site's root pages). |
| `--depth` `<n>` | Levels below the start (default: every level). |
| `--drafts` | Include pages that aren't live (never published, unpublished) and their children. |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--locale`, `-l` `<locale>` | The locale to read or write. |
| `--limit` `<n>` | At most this many pages (default 500). |

## `aronia type <name>`

Describe a content type: its fields, their kinds and constraints (schema.get).

## `aronia types`

List the content types in the host's schema (schema.get), with their kind and fields.

## `aronia unpublish <ref>`

Unpublish an entry (entries.unpublish), or some locales of it. Confirmed first.

| Option | Description |
|---|---|
| `--locale`, `-l` `<locale>` | Only these locales' variants (repeat it for several). |
| `--changeset`, `-c` `<id>` | Write to (or read through) this changeset instead of the current target. |
| `--shared` | Write to the shared draft, even when the current target is a changeset or an agent runs the CLI. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia upload <file>`

Upload a file (uploads.create, streamed): prints its blob (sha256, media type, dimensions). An asset entry references it: create image blob='{"sha256":"…"}' alt=…, or $asset in a plan. Uploads only what the host doesn't have.

## `aronia users`

Users: list them, show one, invite, make a recovery link, set roles, disable, enable or delete (needs users.manage; aronia login --admin for a browser sign-in).

Subcommands: `delete`, `disable`, `enable`, `invite`, `ls`, `recover`, `set-roles`, `show`.

## `aronia users delete <user>`

Delete a user (users.delete): their sign-in methods, grants, tokens and connections go, and their events keep a pseudonymous id. It can't be undone, so it is confirmed first.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia users disable <user>`

Disable a user (users.disable): they sign in nowhere, and their tokens, connections and sessions are revoked at once.

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia users enable <user>`

Enable a disabled user (users.enable).

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia users invite <email>`

Invite someone by email (users.invite): they get a single-use link to register a passkey, valid for 7 days. Inviting an invited user again sends a new link. Without an email sender, --link prints the link instead (valid for 24 hours) for you to pass on, and --open opens it in your browser (to set up your own passkey); both are for a person, and are confirmed first.

| Option | Description |
|---|---|
| `--name` `<name>` | Their name. |
| `--role` `<role>` | A role to grant them (repeat it; needs roles.manage): aronia roles lists them. |
| `--grant` `<grant>` | A role granted within limits (repeat it): role,site=main,subtree=\<page id>,types=article\|tag,locales=en\|nb,own. Limits combine: the grant covers entries that meet all of them (own: entries they created). You can only give a grant you hold yourself with limits no narrower. |
| `--link` | Print the link instead of emailing it (shown once, valid for 24 hours): pass it on yourself, over a channel you trust. |
| `--open` | Open the link in your browser instead of emailing it: for setting up your own passkey. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia users ls`

List the users: state (invited, active, disabled), roles and how they sign in (users.list; needs users.manage).

| Option | Description |
|---|---|
| `--limit` `<n>` | At most this many (default 50). |
| `--after` `<user>` | The next page: the 'next' of the previous one. |

## `aronia users recover <user>`

Make a recovery link for someone who can't sign in (users.recover; you need every permission they hold): opening it registers a new passkey. It goes to their email (valid for an hour); --link prints it instead (valid for 24 hours) for you to pass on, and --open opens it in your browser. For the first administrator on a host without email, run the host's recovery-link command on the server instead.

| Option | Description |
|---|---|
| `--link` | Print the link instead of emailing it (shown once, valid for 24 hours): pass it on yourself, over a channel you trust. |
| `--open` | Open the link in your browser instead of emailing it: for setting up your own passkey. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia users set-roles <user> [role…]`

Set the roles assigned to a user (users.setRoles; needs roles.manage): the roles given hold everywhere, each --grant only within its limits, and together they replace the assigned ones. Roles from configuration and identity providers stay.

| Option | Description |
|---|---|
| `--grant` `<grant>` | A role granted within limits (repeat it): role,site=main,subtree=\<page id>,types=article\|tag,locales=en\|nb,own. Limits combine: the grant covers entries that meet all of them (own: entries they created). You can only give a grant you hold yourself with limits no narrower. |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia users show <user>`

A user: state, roles and where each comes from, sign-in methods and times (users.get).

## `aronia webhooks`

Webhooks: list, create and change them, the event types they can get, send a test message, show deliveries. Redeliver with aronia op webhooks.redeliver.

Subcommands: `create`, `deliveries`, `events`, `ls`, `test`, `update`.

## `aronia webhooks create <name>`

Register a webhook (webhooks.create): its URL, the events it gets and its filters, optionally with documents. Prints the signing secret once.

| Option | Description |
|---|---|
| `--url` `<url>` | Where deliveries are posted (https outside development). Required. |
| `--kind` `<kind>` | events (the default) or revalidate (the cache tags of each publish). |
| `--event` `<type>` | An event type it gets: entry.published, entry.* or *; `aronia webhooks events` lists them (repeat it for several). |
| `--site` `<site>` | Only events about this site (repeat it for several). |
| `--type` `<type>` | Only events about entries of this content type (repeat it for several). |
| `--locale` `<locale>` | Only events in this locale (repeat it for several). |
| `--include` `<what>` | document: each delivery carries the document its event is about, read with your rights when it is sent (entry events only). |
| `--header` `<header>` | An extra request header as "Name: value"; the headers given replace the ones the webhook has. A value on a command line ends up in the shell's history (repeat it for several). |
| `--where` `<json>` | The Query API's where as JSON: only events whose document matches are sent (needs --include document). |
| `--select` `<fields>` | The Query API's select for the document's body (needs --include document). |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia webhooks deliveries <id>`

A webhook's recent deliveries: state, attempts, the last response (webhooks.deliveries).

## `aronia webhooks events`

The event types a webhook can get: each one's label, retention and the document its deliveries carry with --include document (events.types). The event log is `aronia events`.

## `aronia webhooks ls`

List the webhooks: kind, URL, events, whether enabled (webhooks.list).

## `aronia webhooks test <id>`

Send a signed webhook.test message to a webhook now and show the receiver's response (webhooks.test).

| Option | Description |
|---|---|
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia webhooks update <id>`

Change a webhook (webhooks.update): only the options given change.

| Option | Description |
|---|---|
| `--url` `<url>` | Where deliveries are posted (https outside development). |
| `--kind` `<kind>` | events (the default) or revalidate (the cache tags of each publish). |
| `--event` `<type>` | An event type it gets: entry.published, entry.* or *; `aronia webhooks events` lists them (repeat it for several). |
| `--site` `<site>` | Only events about this site (repeat it for several). |
| `--type` `<type>` | Only events about entries of this content type (repeat it for several). |
| `--locale` `<locale>` | Only events in this locale (repeat it for several). |
| `--include` `<what>` | document to carry documents (read with your rights from now on), none to stop. |
| `--header` `<header>` | An extra request header as "Name: value"; the headers given replace the ones the webhook has. A value on a command line ends up in the shell's history (repeat it for several). |
| `--where` `<json>` | The Query API's where as JSON: only events whose document matches are sent (needs --include document); {} removes it. |
| `--select` `<fields>` | The Query API's select for the document's body (needs --include document); an empty value removes it. |
| `--enabled` `<bool>` | true enables it again (resetting its failure count); false disables it. |
| `--no-headers` | Remove all extra headers (send an empty set). |
| `--dry-run` | Run it and roll it back: show what would happen, keep nothing, and get a confirm token. |
| `--confirm` `<token>` | The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal). |
| `--idempotency-key` `<key>` | Repeating the call with the same key returns the first result instead of acting twice. |

## `aronia whoami`

Who you are signed in as in an environment: the actor, its scopes and permissions, the environment's kind, and the server's version (GET /meta).
