# Visibility is content, inherited down the tree, and never wider than its parent

An entry's **visibility** decides who may read it on the Query API: everyone, signed-in visitors, or named visibility
groups ([09](../spec/09-security.md#visibility-m20)). It is designed for M20 after reading how fifteen other CMSs
do it ([read-access.md](../research/read-access.md)). Three parts are hard to reverse once sites depend on them.

1. **Visibility is part of the content.** It is a system property of the entry, drafted into the shared draft or a
   changeset, reviewed, approved, scheduled, versioned, and applied when it publishes, like placement. It is one value
   per entry, the same in every locale and site.
2. **It narrows down the tree.** A tree page's effective visibility combines its own with every ancestor's, and a
   reader must be admitted by each. A page can't be more public than its parent. A content type can declare a minimum
   in code, which works as a level above its entries.
3. **Groups and field rules are declared in code.** The model declares the groups that visibility can name, and which
   fields only some readers get. Editors choose an entry's visibility from those groups. They never make a field
   hidden.

## Considered options

- **An access setting outside the content**, as Umbraco's Public Access, Optimizely's access rights and WordPress's
  visibility work. It takes effect at once, but it can't be reviewed, staged or scheduled with the content it guards.
  In Umbraco the index and caches then lag behind it. Aronia's changesets, approvals and scheduling would all have a
  hole: "members-only until launch, then public" would be a manual step on the day.
- **Restriction by credential only**, as in Storyblok, DatoCMS and Contentful: no per-entry control. Members-only
  content then has to be modelled as separate types or spaces, which editors can't do.
- **Per-entry, no inheritance.** Simpler to compute, but a page created under a members-only section would be public
  unless someone remembered to set it.
- **Content, inherited and narrowing** (chosen).

## Consequences

- Publishing a page's visibility change, or a move, recomputes its subtree's effective visibility, as publishing already
  recomputes paths. A preview stack shows it.
- Narrowing never needs a confirmation. Widening needs the dry run's confirm token and its own permission
  (`content.visibility`), however it comes about: a visibility change, a move into a more public section, or a
  changeset whose recorded value has become wider than what is published (checked when it publishes). A schema plan
  never widens on its own: removing a group that content still names is refused.
- A required reference's target must be readable by everyone who can read the referrer, or publishing refuses it.
  Otherwise "required" would mean `null` for some readers.
- A visibility change in a changeset doesn't protect anything until the changeset publishes. That is how changesets
  work, and the admin shows the drafted change.
