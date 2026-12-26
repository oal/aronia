# Matched lists are kept alike, not shared

Some component lists should have the same items in every language with their own texts, such as a form's inputs or a list of questions and answers. A localized
list is separate in each language, so the lists drift apart, and an invariant list shares the texts too. **A matched list stays a localized list, whole in each
language's variant, and the core carries a change of its items to the drafts of the entry's other languages.** Items have the same keys everywhere.

## Considered options

- **Items in the invariant part, texts in each variant.** The items could never differ. But a component would belong to two parts at once, which merging, conflicts,
  history, sync and publishing all assume it doesn't. Publishing the items would change every live language together, so one missing translation would stop
  them all.
- **Every language's text inside the invariant part.** The simplest to store, but a translation could no longer be drafted, published or permitted by itself
  ([ADR 0003](0003-per-locale-variants.md)).
- **Only warn when lists differ.** Editors would make every change once per language.

## Consequences

- Languages are still published one at a time, so what is live can differ until each has been translated and published.
- One write can change the drafts of several languages, and needs the right to change them all. Someone limited to one language edits texts only.
- Removing an item removes other languages' texts in it, also ones being edited. Those languages get a checkpoint first, so nothing is lost for good.
- A changeset brings the entry's other published languages in with it. Since it publishes everything in it, one that isn't translated stops it until it is translated or taken
  out. Leaving it out without asking would publish something other than what was approved.
- Nothing changes in how content is stored. Turning it on for a list whose languages already differ needs them brought together first.
