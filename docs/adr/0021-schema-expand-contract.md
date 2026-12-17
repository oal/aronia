# Schema changes follow expand/contract, for consumers as well as for storage

The front ends that read the Query API are deployed separately, on their own schedule, with types generated from
an older manifest. Their persisted GraphQL documents name fields too. A schema change that is safe for storage
can still break them. So schema changes follow **expand/contract** for consumers:

- **Renames** (`[RenamedFrom]`) keep serving the old key as a deprecated alias in the Query API, the generated TS
  types and the GraphQL schema, for as long as `[RenamedFrom]` stays in the code. The developer controls the window
  by deleting the attribute once consumers have moved.
- **Retired fields** keep being served, read-only and marked deprecated, until `aronia schema prune`. Their data
  still exists, so this costs nothing.
- **Kind changes** are always done as add the new field, migrate the content, then retire the old field.
- **Schema plans classify each step** as `consumerSafe` or `consumerBreaking`. A rename after its alias is removed,
  a prune, and making an optional field required are breaking. The environment policy can require approval for
  breaking steps.
- **Responses carry a `Aronia-Schema` header** with the manifest hash they were shaped by, so a front end can detect
  that it was generated from another manifest.

The same rules let replicas on different code versions run side by side during a rolling deploy:

- A replica whose code manifest is an **ancestor** of the applied manifest starts normally, provided every step in
  between is expand-compatible (add, rename, retire, localize, index). It refuses to start only when the manifests
  have diverged, or when a step it needs isn't applied.
- A replica that already runs looks for a newer applied manifest and goes by the same rule. Where one that starts would be refused, it goes on
  reading, but writes nothing, does no background work and isn't ready, so that traffic and work move to the replicas on the newer model
  without a gap ([02](../spec/02-architecture.md#hosts-on-an-older-model)).
- The Query API always serves the shape of the **latest applied manifest**. A published document with an older
  `schema_hash` is upgraded when read, using the manifest history (the rename map and defaults). That history is
  data in `schema_revisions`, so older replicas can apply it too. The background rebuild removes the per-read cost.
- `[Computed]` values in a document that hasn't been rebuilt yet keep their previous value until the rebuild.

## Considered options

- **Treat every rename and retire as breaking:** honest, but it makes routine model work need coordinated deploys.
- **Pin the response shape to a manifest the client names:** precise, but the server would have to keep and serve
  every historical shape.

## Consequences

- `aronia schema plan` shows the consumer classification beside the storage effect.
- Removing a `[RenamedFrom]` is a deliberate, reviewable step, and the plan flags it as breaking.
- Codegen marks deprecated fields with `@deprecated`, so editors and linters show them.

## As built (M2-E)

- Retiring is explicit in the code: `[Retired]` on a property or type keeps it in the manifest, served and
  read-only. Removing the property afterwards is the `prune` step (destructive, breaking), so the manifest file, and
  codegen from it, always say what is retired. Removing a property that wasn't retired is a prune too.
- The deprecated alias of a renamed field is served in the Query API's documents and declared `@deprecated` in the
  generated types. A renamed type's entries are moved to the new key when the plan applies (input may still name the
  old one), so a type rename isn't expand-compatible for an older replica; a field rename is: the older replica reads
  the new key and refuses to write the field.

## As built (M2-F)

- Read-time renames go through the **key history** stored with each revision, not through the code's attributes, so
  the contract step (removing `[RenamedFrom]`) only stops serving the alias and accepting the old key in input. Its
  plan step rewrites drafts and documents under the current key; versions stay immutable and are read through the
  history.
- A type rename is classified consumer-breaking: documents, reference stubs and embedded components carry the type
  key, and there is no alias for a discriminator. Input still accepts the old key while `[RenamedFrom]` stays.
- A renamed enum member is consumer-breaking and not expand-compatible for the same reason: a value has no alias, and
  an older replica doesn't know the new member.
- Deprecated aliases are served for nested fields (plain objects and components) as codegen declares them.

