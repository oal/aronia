# @aronia-cms/preview: the preview protocol and the overlay

- The preview protocol (`aronia:ready`/`focus`/`highlight`/`patch`, version 2 since M17-B; `aronia:fields`/`edit` since M17-C, the
  editing in place in `edit.ts`; `aronia:opened`/`region` since M23) is in `@aronia-cms/preview`'s `bridge.ts` and the admin's
  `editor/preview/link.ts`: a change to one is a change to both and to [07](../../docs/spec/07-frontend.md#editing-on-the-page).
- An edit from the page goes through the form's
  `set` (`editFromPage` in `EntryEditor.tsx`), never a write of its own; the fields it may take are `onPage` editors in
  `builtins.ts` (`onPageFields`).
- A rich-text block's stega mark is written before its text (`Stega.MarkBefore`), a plain
  value's after it: the overlay tells them apart by that (`opensWithMark`).
- The overlay trusts only the admin origin the
  host confirms (`IPreviewAdminOrigin`, `Aronia:Admin:Origin`); never fall back to the referrer.
- Every request a preview frame makes
  names its slot (M14-A2: `aronia-preview-slot` on fetches, `aronia_slot` on full-page loads, `?slot=` on the stream;
  `installSlotTransport`, `requestedPreviewSlot`); an adapter reads the session with `previewSessionOfRequest` (or
  passes the slot to `previewSessionOf`), never from the selector cookie alone, which is only the fallback.
