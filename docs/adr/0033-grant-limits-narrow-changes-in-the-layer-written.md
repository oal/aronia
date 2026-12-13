# Grant limits narrow what a person changes, judged where the entry is in the layer written

A grant can be limited to a site, a subtree, content types, locales or the person's own entries
([09](../spec/09-security.md#grant-limits-m21-planned)), designed with M20 and built in M21
([subtree-access.md](../research/subtree-access.md)). Three parts are hard to reverse.

1. **Only a site limit narrows reading.** The other limits narrow what the grant lets its holder change: writing,
   creating, moving, deleting, setting visibility, publishing and approving. A person limited to `/blog` still reads the
   whole site, so they can find their way in the tree, pick references outside it, and translate from another locale.
2. **A page's place comes from the layer being written.** A page can have a published place, a drafted place and a
   place in each changeset, a situation none of the CMSs studied has. A write is judged by the page's place in the layer
   it writes, as that layer stands when the operation runs. Publishing is judged by each entry's place after the
   publish.
3. **Grants add up, and there is no deny.** A grant's limits all apply together; separate grants add their rights. A
   move is checked at both ends. A changeset publish or approval needs the right for every entry in it.

## Considered options

- **Limits that narrow reading too**, as Umbraco's start nodes do. Authors would lose the rest of the tree and
  references outside their part. Umbraco then lets pickers ignore start nodes, which is the same exception with more
  rules.
- **Judging by the published placement only.** A page drafted into a subtree in a changeset would be judged by where it
  was, so a person could create a page under someone else's section through their own changeset.
- **Deny rules** (Sitecore, Storyblok, AEM). The outcome would depend on which rule is most specific, and Adobe's own
  advice is to use deny sparingly.

## Consequences

- One function decides whether an entry is inside a limit, given the layer. Every authoring path that writes or decides
  calls it. The research's advisories were paths that checked a section and not the page.
- Changing a reference that anchors a route (an article's category) is a move and is checked at both ends.
- An approval counts only if the approver could change every entry, so four-eyes never means "approved the part I could
  see".
