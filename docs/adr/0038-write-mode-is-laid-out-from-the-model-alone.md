# Write mode is laid out from the model alone

Write mode ([plan](../plans/write-mode.md), [13](../spec/13-admin.md#write-mode)) lays an entry of a `[WriteMode]` type out as one
document: the things people write flow down the page, and the rest sit as chips under the title. Something has to decide
which field is the title, which flow in the document and which become chips. There were three ways to say it:

1. **Roles on fields**: `[Title]` already exists. A main field (`[WriteMode(Main = nameof(Body))]`) or a role per field
   (`[Lede]`, `[Aside]`) would say exactly what each field is in the document.
2. **A layout in the model**: the type lists its places and chips in order (`[WriteMode(Places = …)]`).
3. **The model as it already is**: the fields' order and `[Display(Group)]`, which the form already uses.

The first prototypes had a main field (the body, with the rest arranged around it). Without one, the document read better:
a list of components, a picture and the text are places of equal standing in the order the model gives them, and the
`/` menu goes to any of them.

## Decision

**Write mode's layout comes from the fields' order and groups, with no main field and no roles.** `[WriteMode]` takes no
arguments. Every field the form shows outside a group is a place in the flow, in the form's order. The first place, when
it is a text field, is the title, and a text field right after it is the subtitle. Every grouped field is a chip, by
group. The slug, computed and retired fields sit as chips too. A place's look follows its kind (rich text written in
place, a component list as blocks, an asset as the picture). The generator refuses `[WriteMode]` on a type with nothing
outside a group to write in (`ARN0039`).

## Consequences

- Groups now shape two layouts: the form's sections and write mode's chips. A field moved into or out of a group moves in
  both. A model that wants a field in the flow and in a section of the form can't have both. The sample's articles show
  that the two usually agree: what a person writes is ungrouped, and what describes the entry (its date, author, tags, SEO)
  is grouped.
- Declaration order matters more: moving `Hero` after `Summary` put the lead image under the subtitle, with no layout
  attribute.
- Nothing about write mode reaches storage, the APIs or a schema plan; `"writeMode": true` and `"placeholder"` are admin
  metadata on the manifest. Adding roles later (option 1) would be additive: a role overrides what order and groups say.
- Write mode renders through the form's own rows (`FieldRow` with an appearance), so every rule the form keeps (conflicts,
  leases, read-only fields, refusals, the preview's links) holds there without a second implementation.
