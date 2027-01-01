# Run Aronia DevTools

Install and run the Aronia DevTools desktop app against your Aronia environments or its built-in demo content.

Install and launch Aronia DevTools, a desktop app that connects to an Aronia host through the Authoring API, then use it to edit content, run operations, and manage a local project. For the reference of the window, keyboard shortcuts, arguments, and settings, see [Aronia DevTools](/docs/ref/devtools).

## Install it

Download the build for your platform from the [0\.1.0-preview.1 release](https://github.com/oal/aronia-devtools/releases/tag/v0.1.0-preview.1), or check [the releases page](https://github.com/oal/aronia-devtools/releases) for newer builds. You do not need .NET installed to run it.

| System | File | How to start it |
| --- | --- | --- |
| Windows (x64) | `aronia-devtools-0.1.0-preview.1-win-x64.zip` | Unpack the archive and run `aronia-devtools.exe` |
| macOS 14 or later (Apple silicon) | `aronia-devtools-0.1.0-preview.1-osx-arm64.zip` | Unpack the archive, move Aronia DevTools to Applications, and open it |
| Linux (x64) | `aronia-devtools-0.1.0-preview.1-linux-x64.tar.gz` | Unpack the archive and run `aronia-devtools` (requires glibc 2.35+, X11 or XWayland, and fontconfig) |

Each release includes a `SHA256SUMS` file with checksums. Because the preview binaries are unsigned, Windows and macOS warn on first launch:

- On Windows, click **More info**, then **Run anyway**.
- On macOS, open **System Settings**, go to **Privacy & Security**, and click **Open Anyway**.

DevTools does not auto-update. Download new versions from the releases page.

## Run it against your environments

Start the app. It reads environments and sign-ins from the `aronia` CLI and prompts you to sign in if needed. Press `Ctrl+O` (`Cmd+O` on macOS) to list environments.

To explore the app offline without a host, launch it with `--demo`:

```sh
./aronia-devtools --demo                          # Linux
.\aronia-devtools.exe --demo                      # Windows
open -a "Aronia DevTools" --args --demo           # macOS
```

Demo mode uses sample content and stores its settings in `demo.json`, separate from `settings.json`.

## Run it from the source

The code is public at [github.com/oal/aronia-devtools](https://github.com/oal/aronia-devtools) under MPL-2.0. Building it requires the .NET 10 SDK:

```sh
git clone https://github.com/oal/aronia-devtools.git
cd aronia-devtools
dotnet run -c Release --project src/DevTools -- --demo
```

Omit `-- --demo` to connect to your own environments.

## Read and edit an entry

Press Space to open the selected entry in a drawer below or beside the grid. The drawer shows the entry's fields, raw JSON, references, and history. Following a reference adds it to your navigation trail, and `Alt+Left` steps back. The **Pages** tab beside **Types** (`Ctrl+Shift+P`) shows each site's page tree.

To edit a field, click it in the drawer, select it and press Enter, or press `F2` directly on a grid cell. Enter saves short text, numbers, dates, and choices. `Ctrl+S` saves all changes in the entry, including Markdown and JSON. `Shift+Enter` inserts a newline, and Escape closes the editor while keeping your draft marked **Unsaved**.

> **Image**
>
> An entry open in the drawer beside the grid, with its heading being edited. The save button names the changeset, and the status bar counts the unsaved entry.

Rich text opens as Markdown. If Markdown cannot represent the full value, the editor switches to JSON and explains why. References and images use pickers, and read-only fields explain why they cannot be edited.

On a local development or test host, saves go straight into your last used changeset, or a new **DevTools edits** changeset, without prompting. On any other host, a prompt asks which changeset to use. Confirming takes a click, or typing the environment's name in production. That selection lasts until you switch changesets, sign in again, or go an hour without saving. Every save creates a draft in the changeset, so nothing goes live until you publish.

If someone else modified the same field, the editor shows both values side by side so you can pick one. Edits to other fields merge without conflict, and you can undo any save. DevTools warns you about unsaved text before switching changesets, changing hosts, or quitting. Unsaved edits stay in memory only, never on disk, and the status bar tracks the count.

## Find an entry

Press `Ctrl+F` in any view other than Project to open **Find an entry**. In Project, `Ctrl+F` searches the log instead. Enter an entry ID with an optional `:locale` or `@version`, a path such as `/docs/routes` or `docs:/en/routes`, a full URL, or text keywords. Results load 20 at a time with title, type, locale, status, path or ID, and matched snippet. Use arrow keys to navigate, Enter to open, and Escape to close.

> **Image**
>
> Find an entry searches by ID, path, URL, or keywords, showing each result's type, locale, status, address or ID, and matching text.

## View a changeset's content

Press `Ctrl+E` or click **No changeset** in the top bar to list active changesets, including those in review, approved, or scheduled. Selecting one switches the grid, drawer, queries, and references to that changeset's view, and displays its name and state in the top bar. Press `Ctrl+Shift+E` or click the close icon to leave it while keeping your query and scroll position.

The grid's marks show how each entry relates to the changeset. See [See content as a changeset has it](/docs/ref/devtools#see-content-as-a-changeset-has-it).

If the changeset is published, closed, or deleted while you view it, DevTools notifies you and returns to the base view. State refreshes on manual reload and when the window regains focus. New windows start without a changeset selected, suggesting your last used one and the one set by `aronia cs use`.

Select multiple rows with Shift and arrow keys, by dragging, or with `Ctrl+A`. Toggle individual rows with `Ctrl+Space` or `Ctrl+click`. **Set a field** (`F2`) updates one field across up to 500 selected entries at once, showing a preview before writing. Markdown, JSON, and file fields are excluded from bulk edits.

## Run an operation

Open **Operations** (`Alt+0`) or use `Ctrl+P` to search every operation on the host by name or description. Operations that cannot run from DevTools appear with a reason.

The form lists required inputs first. Optional inputs appear as clickable pills to add to the payload. Because omitting a field, sending `null`, and sending an empty string are distinct in the API, each field has a menu to pick among them. Press `Ctrl+T` to load a host example, or `Ctrl+J` to view the full JSON payload.

> **Image**
>
> The generated form for entries.create. Required inputs come first, and Check runs the call as a dry run.

Press `Ctrl+Enter` to proceed. Read-only operations return immediately. Write operations run a server-side dry run first, displaying a review with the target environment, affected records, diffs, and anything the host could not simulate. Reviews expire after ten minutes. If one expires or content changes underneath it, click **Check again**. Editing inputs or switching environments clears the review.

> **Image**
>
> A dry-run review for entries.update on the local development host: before and after fields, target, draft state, and buttons to run or edit.

Confirmation rules depend on the environment. See [Confirmation rules](/docs/ref/devtools#confirmation-rules). If a request times out or drops, the host may have already executed it. Click **Ask again** to retry with the same idempotency key so the host does not apply it twice. Starting a fresh review creates a new call instead. Secrets such as new tokens are shown once with a copy button.

## Work with the project on this machine

**Project** (`Alt+P`) works even without an open environment. Open a folder containing `aronia.json` with `Ctrl+Shift+O` or drag it onto the window. Opening a folder is read-only. Clicking **Start** runs the project's `aronia dev`, prompting once per folder before executing local code.

The log buffer holds up to 50,000 lines or 8 MB. Press `Ctrl+F` to search it and `F8` to jump to the first error. Build errors stay pinned at the top until you save a fix. **Check the setup** runs `aronia doctor` and shows copyable commands for any issues found.

> **Image**
>
> The Project view with the local project running, showing host and site addresses alongside the live log.

**Content** (`Ctrl+3`) lets you apply the seed or another plan file, export into the seed, or reset content on the project's open environment. Every action shows a dry-run review first. Exporting into the seed and resetting content are enabled only on local development or test hosts. A reset requires admin rights, deletes all content, and reapplies the seed while keeping users, sign-ins, and uploaded files.

Closing the window waits for any running plan, reset, or seed export to finish before stopping the project. Closing a second time cancels the wait. With an older CLI, the project may keep running if DevTools crashes, and the UI warns when that applies.

## Between environments

A push copies published content from one environment to another. Start it from Sync's actions or the command palette, either from or to the open environment. The review lists entries to send, entries skipped because they changed on the target, files to transfer, and whether the push publishes immediately or waits for approval. Stopping a push publishes nothing, and a subsequent push resumes from where it stopped. Pushes are blocked when both sides share a URL or database ID, or when either side is a restored copy.

> **Image**
>
> A push from staging to local, reviewed before running: skipped entries, entries to send, and items the check cannot preview.

When a database was restored from another environment, a banner appears in every view. On non-production hosts, jobs, webhooks, email, embeddings, pulls, and file fetches stay disabled until you adopt the database. Production hosts keep outbound work running, but pushing remains disabled on any restored database until adopted. **Adopt database** in Sync claims the database for the current environment after reviewing what will be cleared. **Fetch files** downloads missing media for pulled content.

Run **Pull content from another environment** from the command palette (`Ctrl+P`) to pull published content from a configured source. After a dry-run review, it runs in stages and reports progress.

For how sync works and what restored mode holds back, read [Environment sync](/docs/topics/sync).

## Check that it worked

- With `--demo`, the window opens with sample content and asks for no sign-in.
- Without `--demo`, `Ctrl+O` lists the environments configured in the `aronia` CLI.
- With an environment selected, the Content view lists entries, and pressing Space opens one in the drawer.
- In Operations, a read-only operation returns immediately, and a write operation shows a dry-run review before it can run.
- In Project, opening a folder with `aronia.json` shows the project and its log, and **Check the setup** reports no blocking issues.

Source: https://getaronia.com/docs/how-to/run-devtools
