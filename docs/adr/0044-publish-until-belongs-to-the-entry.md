# The time an entry is published until belongs to the entry

An editor can say that a page or a form is published until a time. An expiry could already be made as an unpublish in a scheduled changeset, and publishing from a
time stays that way. **Publish until is instead kept with what is published.** It is set with a publish, approved with it, and kept by later publishes.

## Considered options

- **A scheduled changeset with the unpublish, made for the editor.** Little to build. But an approval is of the entry as it was published then, so where approval
  is required, any later publish of the entry makes the scheduled unpublish fail. It also runs as the person who scheduled it, and fails when that person is
  disabled or deleted. A page whose text was corrected in March would stay up after its end date.

## Consequences

- Aronia itself takes the entry down, not the person who set the time.
- It is future published state: validating a publish or a scheduled changeset has to count with it, as it does with scheduled changesets.
- A time that something live would stop is refused when it is set, not at night when nobody sees it. A page with pages below it is not taken down with them.
- The time is part of what is published, so environment sync carries it.
- At its time, everything ending then comes down under the publish lock, except a part whose old end is exactly that moment and that a scheduled changeset due then sets or clears; that time is the later will and the part stays up. A scheduled changeset due then tries to publish in the same transaction as the takedowns due by then, validated on the state after both. Each due changeset gets its own attempt, and when more than 500 entries are due the joint attempt keeps only the entries related to it. The takedown stays Aronia's own act, so the changeset's author and approvals don't cover it. A refusal leaves out what live content still needs, language by language, with bounded calls and no subset search. An unexpected database fault in a takedown is isolated to the failing entry and recorded without database text.
- There are two ways to an unpublish at a time. The one in a changeset is for a planned change of several entries.
