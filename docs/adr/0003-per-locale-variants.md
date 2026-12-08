# Locales are independent variants plus an invariant part

An entry has an invariant part, holding the fields shared by all locales, and one variant per locale. Each part has
its own immutable versions and its own published version. A changeset can bundle several parts so they go live
together. Whole-document versions copy every translation on any edit and make per-locale publishing
impossible. A master-language model works, but it hides a trap: a non-master branch can't be published before
the master, and that is discovered only when a scheduled publish fails. An explicit invariant part, with publish
order checked when a changeset is validated, keeps the independence without the trap.

## Consequences

- An entry is live in locale L when its invariant part and its L variant are published.
- Locale fallback is applied when content is read. Nothing is copied.
- Changing a field between localized and invariant is a schema-plan step (`localize`, or a content migration).
