# Translate an entry

Add a language to an entry in the admin, CLI, or API, translate its fields, and publish the variant.

> **At a glance**
>
> Start from an entry whose content type has localized fields and whose site lists the locale in `[Site]`.
>
> - `entries.addLocale` (or `dotnet aronia locale add`) creates a draft variant without publishing it. Pass `--from` to copy another locale's values ([add a locale to an entry](/docs/how-to/translate-content#add-a-locale-to-an-entry)).
> - In the admin, **Translate** shows a reference locale beside each localized field with a **Copy** button per field. Missing languages appear under **Not translated yet** ([translate in the admin](/docs/how-to/translate-content#translate-in-the-admin)).
> - In a matched list, adding, reordering, or removing an item updates every language. Locale-scoped grants can edit only their assigned languages' text ([matched lists and translator grants](/docs/how-to/translate-content#matched-lists-and-translator-grants)).
> - `entries.publish` publishes every variant with unpublished changes unless you pass `locales`. `entries.unpublish` keeps a variant's values as a draft ([publish the translation](/docs/how-to/translate-content#publish-the-translation)).
> - A tree page's variant cannot publish while its parent is not live in that locale (`parentNotLive`).

Add another language to an entry, translate its fields in the admin or through the API, and publish the translation. For how locales, variants, and fallback work, read [Localization](/docs/topics/localization).

You need:

- A locale that the entry's site lists in `[Site]`. The first locale is the default. See [Pages and routes](/docs/topics/routes#locale-url-strategies) for locale codes and `UrlStrategy`.
- A role or token with write permission for the entry. When a change adds or removes items in a matched list, you also need write permission for every locale you touch. See [Matched lists and translator grants](/docs/how-to/translate-content#matched-lists-and-translator-grants).
- `content.publish` and any approval your site requires when you publish the translation. See [Drafts and changesets](/docs/topics/changesets).

## Add a locale to an entry

Write to a locale for the first time, or call `entries.addLocale`, to create a locale variant. A new variant always starts as an unpublished draft.

With `entries.addLocale`, the variant starts either empty or as a copy of another locale's current values (`from`), with optional initial values. Any value a field held before it was localized carries over into an empty variant. A copy skips computed fields, retired fields, and any field you lack [permission](/docs/ref/permissions) to set. When permission blocks a field, the response includes a `fieldNotCopied` warning naming that field.

```sh
dotnet aronia locale add /about nb --from en     # the nb variant, copied from en
dotnet aronia set /about heading="Om oss" --locale nb
dotnet aronia publish /about --locale nb
```

Over [MCP](/docs/ref/mcp-tools), this operation is `add_locale`. Over the [Authoring API](/docs/ref/authoring-api), it is `POST /api/authoring/v1/entries/{entry}/locales`.

The locale must belong to the entry's site. For a shared entry with no site, it can belong to any site. The host refuses the call with `notSupported` if the type has no localized fields, and with `variantExists` if the entry already has that locale. Its `fields` input accepts localized fields only.

Reads and writes target one locale at a time. Pass `--locale` in the CLI or `locale` in an operation's input. If you omit it, Aronia uses the site's default locale.

A read combines the entry's invariant part with the locale's variant, and `sys.locales` lists every variant the entry has. A write routes each field to the part that holds it, so a single patch can update both invariant and localized fields.

## Translate in the admin

When you open an entry in the [admin](/docs/editor-guide), the bottom bar shows a language menu. On phones, you find it inside the "…" menu. Existing variants appear in site order with their status under **Languages**. Missing locales appear under **Not translated yet** with an **Add {language}** button. New variants start either empty or copied from an existing locale inside your active draft or request. Invariant fields stay shared across all locales.

Select **Translate** beside Browse and Edit in the bottom bar to open the form with a read-only reference locale beside each localized field. Use **Compare with** to switch the reference locale. The admin remembers your last compare locale per tab if the entry has that variant. Otherwise, it falls back in order to the site's default locale, the last locale you opened for that entry, or the first other variant.

Each localized field shows a **Copy** button to pull the reference value into the current locale, or displays "Same as current" or "Not in {language}". Components, plain objects, and lists align item by item. Components inside rich text do not show a side-by-side reference, and invariant fields are not duplicated.

### Matched lists and translator grants

In a [matched list](/docs/topics/content-model#matched-lists), such as form inputs, adding or reordering an item updates every language. Empty text fields display another language's text as a hint, and the language menu flags languages with missing text. Removing an item prompts for confirmation if other languages have text in it.

The removal toast offers **Undo**, which restores the item and its text across every language in one save while keeping later edits to other items. If a language's prior version is gone, the item restores empty in that language with a notice. Dismissing the toast, removing another item, or leaving the field clears the undo option.

When you publish a matched list, pick the languages to publish as usual. Incomplete languages note what is missing. Requesting approval or scheduling includes every language with a draft, flags incomplete ones, and lets you remove them on the request page.

To restrict a translator to specific languages, scope their grant to those locales. Pass `--grant editor,locales=nb|nb-NO` to `dotnet aronia users set-roles`, or set `Locales` in [`Aronia:Access:Grants`](/docs/ref/configuration). Locale-scoped grants allow editing only those variants. They never cover the invariant part, tree placement, moves, or deletes.

## Publish the translation

By default, `entries.publish` publishes the invariant part and every variant with unpublished changes. You can narrow what it publishes:

- Pass `locales` to pick specific variants, or `[]` to publish the invariant part alone.
- Pass `invariant: false` to exclude the invariant draft.
- Pass `publishUntilLocales` to choose which parts an end time applies to (`[]` applies it to the whole entry through its invariant part).

`entries.validate` accepts the same `locales` and `invariant` options for the first entry. `entries.unpublish` also accepts `locales` to take specific variants offline. Unpublishing a part keeps its values as a draft, so you can publish it again later.

In the admin, the publish dialog ticks only the language you have open, and you can tick any other languages that go with it. Shared fields publish with any ticked language, or on their own when you tick none. See [The entry editor](/docs/editor-guide/editor#publish).

A [changeset](/docs/topics/changesets) holds drafts per part. `changesets.addEntry` forks the parts you name in `parts` (`invariant` and locale codes). That lets you put a translation into its own changeset for review and publishing while other edits stay in the shared draft or another changeset. You can also pass `changeset` to `entries.addLocale` to create the variant directly in that changeset.

You can publish a tree page in a locale only when its parent is live in that locale. Publishing an `nb` variant under a parent that is live only in `en` fails with `parentNotLive`. Publish the parent's `nb` variant first, or publish both in the same changeset.

## Check that it works

- In the admin, check that the language appears under **Languages** with its status and that the entry's `sys.locales` lists the variant.
- Run `dotnet aronia get /about --locale nb` and verify the translated values.
- Open the page at its localized URL or preview it. See [Locale URL strategies](/docs/topics/routes#locale-url-strategies). If the page is not live in that locale, the URL falls back as described in [What reads return](/docs/topics/localization#what-reads-return).

Source: https://getaronia.com/docs/how-to/translate-content
