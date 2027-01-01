# The CLI and codegen

- `src/Aronia.Cli` is the `aronia` .NET tool. It references no other Aronia assembly ("protocol only"; it has its
  own copy of the manifest's wire shape). It must stay trim-safe: `IsAotCompatible` turns the trim, AOT and
  single-file analyzers on, warnings are errors, and JSON goes through `CliJsonContext` only.
- A native AOT publish (`dotnet publish src/Aronia.Cli -c Release -r linux-x64 -p:PublishAot=true`, the v1
  distribution) restores against its own `packages.aot.lock.json`, which covers every RID the CLI ships for. After
  a dependency change, refresh it with that publish (not `dotnet restore -r`) and commit it.
- Run it from the repository with `dotnet run --project src/Aronia.Cli -- <args>`. It finds `aronia.json` in the
  working directory or a parent; the sample's is `samples/aronia.json`.
- Every command prints through `CliOutput` (the envelope and exit codes in
  [08 Agents](../../docs/spec/08-agents.md#output-contract)) and fails by throwing `CliProblemException`.
- `ConsoleStreams` opens the standard streams: a redirected stdout, stderr or stdin is UTF-8 without a byte order
  mark, and a terminal keeps the console's own. Don't use `Console.Out`, `Console.Error` or `Console.In` directly
  outside it.
- Commands live in `src/Aronia.Cli/Commands` (one file per area), each a thin layer over an operation run through
  `Exec.RunAsync` (sign-in, the catalog from `GET /operations`, confirmations, the envelope's meta). Never hand-write an
  operation's input shape: bind it from the catalog. `Host/` is the HTTP side (`Connection`, `OperationCaller`,
  credentials), `Plans/` the YAML reader and writer, plan files and export, `Mcp/` the stdio MCP server, `Skill/` the
  skill and the CLI reference generators.
- `Plans/PlanOrder.cs` orders every `export --into` step and `Plans/PlanShells.cs` builds its step shells before
  `Plans/PlanMerge.cs` and `Plans/PlanImages.cs` merge each entry's and image's visibility, fields and blob once through
  the writer list in that order. A `set` step keeps
  its place (only a set step about an image that only `$asset` values make moves after its first maker), and
  `PlanExport` leaves blob downloads to that merge. Resolve a step's references through `Target` and `IdOfKey` (as the
  reference walk in `PlanMerge` does), never by comparing text: `{ $key: "asset:<hash>" }` names an image. Markdown
  links count only in rich-text fields, read from the stored document's link marks.
- `PlanExport.CheckTranslationsAsync` is the one check that a final plan (plain or `--into`) makes every locale the
  host has a variant in, for entries and images; don't add locale warnings in the merge or `PlanImages`.
- `PlanValueMapper.ParseMarkdown`/`ParseHtml` accept conversion warnings when comparing `$markdown`/`$html`;
  only text the host refuses compares unequal. A `$asset` without a `type` walks every asset type's fields.
  Its decimal rule, allowed-node walk, rich-text mark removal, link keys and reference shapes are the core's `FieldDecimal`,
  `RichTextAllowed`, `RichTextMarks`, `LinkRules` and `ReferenceRules`, compiled in through the project file; don't copy them.
- The docs snapshot in `Docs/pages/` is generated from the website with `node scripts/import-docs.mjs [base URL]`
  (default `https://getaronia.com`); after docs change, rerun it and commit `Docs/pages/` and `Docs/LICENSE.md` (CC BY-SA
  4.0). It resolves links against `https://getaronia.com` whatever the base URL is, rewrites only getaronia.com and the
  base host, and refuses non-`text/markdown` pages, pages not starting with `# `, control characters other than tab and
  newline, stored links to a non-getaronia base host, path file/directory conflicts, and a list with less than 80% of the
  committed snapshot's pages unless `--allow-fewer-pages` is passed. It is embedded as plain resources named
  `Aronia.Cli.Docs.pages/<path>.md`; `docs read` must return whole pages and sections, so `Exec.Print` is called with
  `full: true`.
- `tests/Aronia.Cli.IntegrationTests` runs the CLI in process against a `AroniaTestHost` of the sample model
  (`CliSession`: its own config folder and environment variables, none of the machine's), and `aronia mcp` as a process
  against a host started with `listen: true`. After changing commands, options or descriptions, regenerate
  `docs/reference/cli.md` and the sample's skill (`samples/.claude/skills/aronia/`) with `ARONIA_UPDATE_SNAPSHOTS=1`
  and commit them; tests fail while they are stale.
- Commands the CLI prints for someone to run (fixes, the confirm flow's command line, hints) go through `Invocation`
  (`Invocation.Fix("login")`, `{Invocation.Prefix} login` in prose), never a literal `aronia …`: it prints `dotnet
  aronia` under the `dotnet` host, `npx aronia-cms` from the npm wrapper, `ARONIA_COMMAND` when set. Test contexts set
  `ProcessPath` to a native binary, so tests see `aronia …`.
- The generated AGENTS.md block and skill are fixed text, never `Invocation`: the block says `dotnet aronia`, and the
  skill says `aronia` plus one line naming `dotnet aronia` and `npx aronia-cms`, so files don't change with the launcher.
- Agent files (AGENTS.md, CLAUDE.md, the skill) are read and written only through `Skill/AgentFiles.cs`: strict UTF-8
  (a byte order mark is kept, other encodings refused), checks before the first write, and a temporary file in the
  resolved target's folder renamed into place only when the target did not change.
- The CLI keeps credentials in `$ARONIA_CONFIG_DIR` (else `$XDG_CONFIG_HOME/aronia`); tests and scripts set
  `ARONIA_CONFIG_DIR` so they never touch yours (a named config folder also keeps token secrets out of the OS
  keychain unless `ARONIA_KEYCHAIN=1`; tests replace `CliContext.OpenKeychain` with one in memory, never the machine's). Under Claude Code `CLAUDECODE` is set, so the CLI acts as an agent
  (agent token, per-client changeset, no prompts); `ARONIA_AGENT=0` turns that off.
- The CLI's browser sign-in (`src/Aronia.Cli/Host/BrowserSignIn.cs`) talks to `Aronia.Identity` as the first-party CLI
  client (`AuthorizationServer.CliClientId`); its tokens are the person's and may mint only the agent token (the rule is
  in `CreateTokenHandler`). Tests script the browser through `CliSession.Browser` (`CliContext.OpenBrowser`); never let
  a test open a real one. The device sign-in (`aronia login --device`, or when no browser opens) prints the link with
  the code: tests read it with `CliSession.ErrorSoFar()`, approve it with `SignInBrowser.ApproveDeviceAsync`, and set
  `CliSession.Delay` to advance the host's clock (polling waits use `CliContext.Delay`).
- To use the stdio MCP from Claude Code in a project (the sample: `samples/`), put a `.mcp.json` beside `aronia.json`
  and sign in once (`aronia login`); the server signs in with the agent token itself:

  ```json
  { "mcpServers": { "aronia": { "command": "aronia", "args": ["mcp", "--env", "local"] } } }
  ```

  From this repository without installing the tool, use `"command": "dotnet"` with
  `"args": ["run", "--project", "../src/Aronia.Cli", "--", "mcp", "--env", "local"]`. Don't add it to anyone's own
  configuration for them.
