# One stage for browsing, editing and reviewing

The admin grew a view for each milestone: a form beside the preview (M13), a full screen that edits on the page (M22 and M23), write
mode (ADR 0038), a changeset's page (M8) and a page to compare it on (M24). Each works. Together they mean three editors and
two reviews with their own frames, controls and sessions, and people have to learn which one they are in. There were three ways on:

1. **Tidy each view**: shared headers and wording, the same five views.
2. **A better form**, with the preview as a companion that can be hidden: the way most content systems work.
3. **The page in the middle of everything**: the site's own page fills the window, and browsing, editing, translating and reviewing
   are modes of it.

Clickable prototypes of all three were compared. People found their content fastest in the third with the site's tree beside it, and
the full screen and the marked-up review were already what they liked best in the admin.

## Decision

**One stage shows the thing itself, one panel is where you pick, and one bar holds the place and the action.** The entry editor's frame, which already outlives the entry it shows, becomes the stage. The full
screen, its sessions and its bar, and the separate compare page are removed as the stage takes over what they do. The form stays, as a
drawer over the same session. Write mode stays as the way a `[WriteMode]` type is edited on the stage, laid out as ADR 0038 says;
its Write / Canvas switch goes.

## Consequences

- A site needs a preview address to get the most from the admin. Without one the stage holds the entry's document or form.
- What the overlay can do decides what can be done on the page. A site with an older `@aronia-cms/preview` edits more in the drawer.
- There is one editor session per entry, locale and layer, and one place that draws conflicts, leases and refusals.
- Everything about the frame, the browser flows and the demonstration's scenes changes. Rules, operations and storage don't.
- The addresses the CLI and MCP hand out keep working; `/admin/preview` and `/admin/changesets/{id}/compare` lead to the stage.

## Left out

- **Formatted text edited in the page's own type**, inside the site's frame. It needs an editor in `@aronia-cms/preview`, which every
  site would carry. The editor over the text's region is enough.
- **A reason for each change an agent made.** Aronia stores one description for each changeset. It needs a field in the operations.
- **Sending back one entry of a changeset** while the others go on. `changesets.reject` is about the whole changeset.
