# The admin redesign: one panel, one stage, one bar

For those who build it. Decided with the repository owner after fifteen rounds of clickable prototypes, on 2026-12-27. What the
admin does is in [13](../spec/13-admin.md). The one hard decision is [ADR 0045](../adr/0045-one-stage-for-browsing-editing-and-reviewing.md).

**Status, 2026-12-28.** A1 to A4, B1, B2, B4 and C1 to C3 are merged into `feat/admin-redesign`. B3 is in review
([#892](https://github.com/oal/aronia/pull/892)). Left before the branch goes to `main`: B3 and the writer's first week. D1 to D3 follow on `main`.

## Why

People who build sites on Aronia like what the admin can do, and find it clumsy to use. The causes in the admin before this:

- Finding something starts with its type. The tree, the type lists and the media library are three places, and the tree goes away
  when an entry opens.
- There are three editors (the form beside the preview, write mode and the full screen) and two review pages (the changeset's
  and compare), each with its own controls.
- The frame changes between a sidebar, a rail of icons and nothing at all.

**The goal:** a person who writes, and has never seen the admin, is productive on their first day. When two things compete, the
one that saves a writer time wins over the one that looks better.

## The rule

**The panel is where you pick. The stage shows the thing itself. The bar says where you are and holds the main action.** The
three are on every page of the admin, in the same place.

| Part | What it is |
|---|---|
| **Panel** (left, 340 px) | Tabs **Site**, **Today** and **Assistant**. Open the first time; after that as the person left it. Its foot has Statistics, People, System, help and the person. |
| **Stage** | The page on the real site, in the preview's frame. An entry without a page shows the page that uses it, or its form. A section such as People is a plain document. |
| **Bar** (bottom) | The address as steps, the mode (**Browse**, **Edit**, **Translate**), the device width, where edits go with the save state, and one main action. |

On a phone the stage comes first with the panel closed. The panel then covers the page and closes when something is picked.

## What a person can do, and where

- **Find.** One box in the panel searches pages, other entries, changesets, people and sections, and takes an address. Ctrl/Cmd-K
  focuses it. The Site tab has the tree, then **Also on the site**: the other types, Media, Menus, Site settings, Redirects.
- **Read the tree.** An icon says what a row is, bold what holds other pages, a line of at least 3:1 what sits under what, and the
  open page is filled. A pencil marks an edit in the shared draft and layers one in a changeset. A section with over 40 pages shows
  the first ones, those with edits and the open one, and **All 2,140**, which opens the list on the stage.
- **Edit.** Plain text in place. Anything else over its region, in the field's own editor. **All fields** opens the form as a
  drawer beside the page. A `[WriteMode]` type opens its document on the stage in Edit, and its page in Browse: there is no
  Write / Canvas switch any more. The tools for text stand in one strip over the bar.
- **Carry on.** Today lists what waits for you, what you asked others to look at (**With an editor**), **Carry on writing** (your
  unfinished pages, a click away from the end of the text), changesets in progress, scheduled ones and what was published lately.
- **Publish.** The action is about the page on the stage: **Publish this page**. The dialog ticks that page and lists your other
  edits, and those of others, unticked. A page with something to fix can't be ticked and doesn't hold the others back. It says so
  when a page is the same as on the site. **Schedule…** and **Ask for approval…** are in the same dialog.
- **Review.** The changeset's pages on the stage, marked up. The panel lists entries and changes to step through, with ticks. The
  text differences are one press away. Approve, Send back and Publish are in the bar.
- **Go back.** History shows an earlier version on the stage, and brings back all of it or one field.
- **Decide a conflict** at the field on the page. The main action says **1 to decide** until then.

## Building it

### Rules for the build

- **No new rule in the admin.** What may be published, moved or approved is the core's answer, as before.
- **One session per entry, locale and layer.** The stage, the drawer and a field over the page write through the same
  `EditorSession`. No step adds a second way to write.
- **The frame never remounts** when the mode, the panel or the drawer changes. That costs a new token, a new stream and the
  scroll position.
- **An older overlay on a site keeps working.** The admin asks for a feature by name before it uses it, as M23 and M24 do.
- **Addresses keep working:** `/admin/changesets/{id}` (the CLI and MCP hand it out), `/admin/entries/{id}` with `locale`,
  `changeset` and `field`, and every section's.
- **A site without a preview address** has a stage too: the entry's document or form.
- **WCAG 2.2 AA**, English and Norwegian, light and dark, and reflow at 320 px in every step, not at the end.
- `data-testid`s stay where the thing they name stays. A step that moves something changes the browser flow that used it.

### Operations it uses

No new operation is needed for the steps below. `entries.publish` got one field, `with`.

- **Several ticked pages** publish together with `entries.publish` and `with`
  ([06](../spec/06-api.md#publishing-entries-together)), judged by one dry run and live in one transaction. Scheduling them and
  asking for approval go through a changeset: `changesets.create`, `changesets.addEntry` with `move` for each, then
  `changesets.schedule` or `changesets.requestReview`. A step that fails leaves the changeset, and the dialog links to it.
- **Carry on writing** is `entries.find` with `editedBy=me` and the statuses of unpublished edits, newest first.
- **One entry out of a scheduled changeset** is `changesets.unschedule`, `changesets.removeEntry`, `changesets.schedule` with the same
  time. A scheduled changeset takes no writes ([03](../spec/03-content-model.md)), so an approval may be needed again. The dialog
  says that before it starts, and shows where it stopped when a step fails.

## Steps

Each step is one pull request, reviewed on its own.

- **Built:** the frame (A1), the tree in the panel (A2), Today (A3), Find and the assistant's tab (A4), the entry on the stage (B1), a field over the
  page (B2), the phone (B4), the publish dialog (C1), the review on the stage (C2), and history, conflicts and taking one entry out of a scheduled
  changeset (C3). From B3, the `[WriteMode]` document on the stage and the picker of links.
- **B3, the rest, in review:** the strip of tools over the bar in every rich text, the caret at the end of the text from **Carry on writing**, and the note
  that says who has the page for approval.

### D. The rest

| Step | What | Needs |
|---|---|---|
| **D1** | Type lists, media and redirects on the stage, with their filters in the panel. The media picker is the library with **Use picture** in the bar | A2 |
| **D2** | Statistics, People, System, the person's settings and the schema plan as plain documents with one heading, one width and one way back | A1 |
| **D3** | A sweep: unused styles, strings and components out; accessibility, Norwegian and dark; the demonstration's scenes and their pins; the website's guides | all |

The branch goes to `main` after group C, when no page has two
ways to do one thing, and D follows as ordinary pull requests. Before that merge a new tester does the writer's first week
([below](#how-we-know-it-works)).

## How we know it works

Each step keeps the admin's tests, stories with axe in both languages and themes, and the browser flows it touches
(`E2E_ONLY=… scripts/e2e-admin.sh`). The prototypes' testers found faults that a click-through missed, so these are browser checks
of the real admin, in a flow of their own (`stage`, in one part of `E2E_PARTS`):

1. Choose words with the mouse, press Link, type in the picker, pick a page: those words are the link, and nothing was typed into the text.
2. Choose words, press Bold: they are bold and still chosen. Press Bold with nothing chosen, type: the new words are bold.
3. Change words inside a link and before it, then undo: the link stays on its words.
4. Split a paragraph in an unfinished draft with Enter: the first half stays, after Undo too.
5. Paste four paragraphs: they are four paragraphs.
6. Ask for approval: the page stays on the stage, Today lists it under **With an editor**, and it isn't counted as waiting for you.
7. Come back the next day: the unfinished page is in Today, and opens with the caret at the end of the text.
8. Take one page out of a scheduled changeset: the others keep their time.
9. All of 1 to 5 at 390 × 844 with touch.

**The writer's first week** is a script for a tester who has never seen the admin: write an article with a picture and a link, change
it, paste one from a word processor, see it on a phone, ask for approval, find yesterday's work, change a picture. The bar for the
merge to `main` is that every job is finished without help, and that the tester would rate their own productivity at 8 of 10 or more. A
person who writes for a site is a better tester than an agent.

## Left out

- **Formatted text edited in the page's own type**, inside the site's frame. It needs an editor in `@aronia-cms/preview`, which
  every site would carry. Over its region is what M23 does, and it is enough to start with.
- **A reason for each change an agent made**, so that a review can point at one the note leaves out. Aronia stores one description per
  changeset. It needs a field in the operations.
- **Sending back one entry of a changeset** while the others go on. `changesets.reject` is about the whole changeset. Until there is an
  operation, the message can name the entry.
- **Renaming abandon.** The button keeps the glossary's word.
