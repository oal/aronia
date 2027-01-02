# @aronia-cms/preview: the preview protocol and the overlay

- The preview protocol (its version, features, limits, message types and readers) is `protocol.ts`, for the overlay and the admin
  (`@aronia-cms/preview/protocol`): change it there and in [07](../../docs/spec/07-frontend.md#the-admin-preview-pane), never in a copy. It
  imports nothing and touches no DOM. `bridge.ts` and the admin's `editor/preview/link.ts` send the messages. A deployed site's overlay
  can be older or newer than the admin: keep version 2 and the shapes, and name a new ability in `PREVIEW_FEATURES`. The admin
  demonstration's `demo/public/preview/article.js` writes the version out itself.
- An edit from the page goes through the form's
  `set` (`editFromPage` in `EntryEditor.tsx`), never a write of its own; the fields it may take are `onPage` editors in
  `builtins.ts` (`onPageFields`).
- A rich-text block's stega mark is written before its text (`Stega.MarkBefore`), a plain
  value's after it: the overlay tells them apart by that (`opensWithMark`).
- Comments (`comments.ts`, `quote.ts`): the browser tints the words (CSS custom highlights), the rest is in a shadow root of its own. Never write to the site's elements.
  What the overlay draws is placed through `placingOn` (`layer.ts`), as a site may position or zoom its `body`. A press the overlay cancels must still
  focus the frame, or the admin doesn't hear it. The demonstration runs this code (`packages/admin/demo/preview-comments.ts`).
- The overlay trusts only the admin origin the
  host confirms (`IPreviewAdminOrigin`, `Aronia:Admin:Origin`); never fall back to the referrer.
- Every request a preview frame makes
  names its slot (M14-A2: `aronia-preview-slot` on fetches, `aronia_slot` on full-page loads, `?slot=` on the stream;
  `installSlotTransport`, `requestedPreviewSlot`); an adapter reads the session with `previewSessionOfRequest` (or
  passes the slot to `previewSessionOf`), never from the selector cookie alone, which is only the fallback.
- A browser replaces the text node when the text is cleared (with a `<br>`) and adds nodes for a new line, so an edit's guard must snapshot and watch all of the region's children, not only the original text node (`InPlaceEdit` still keeps `this.node` and restores `this.children` when the edit ends).
- `beforeunload` fires when a navigation *starts*, before the new document's response arrives, and the old page stays interactive while it is in flight. Never clear a preview reload's marker (`markReload` in `slot.ts`) on an uncancelled `beforeunload`, or an edit starting during a slow reload can't stop it (`stopReload`). Clear it only when the event is cancelled (`defaultPrevented` or a non-empty `returnValue`, decided after all handlers ran), when the reload throws, or when the edit stops it.
