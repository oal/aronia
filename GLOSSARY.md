# Aronia

An open-source CMS where editors, developers and AI agents create, change and publish structured content. Websites
read it through a Query API, or the host renders them itself with Razor.

## Content

**Entry**:
A single piece of content with one stable identity, such as an article, an author, a landing page or an image.
Everything editors manage is an entry.
_Avoid_: Document, item, node, IContent, block (for standalone content)

**Content type**:
The definition of what fields an entry of a kind has and how it behaves (routable, singleton, localized, …).
_Avoid_: Model, schema (for a single type), page type, block type

**Component type**:
A content type for a reusable structured fragment that lives inside an entry's fields, such as a hero, an FAQ item
or a feature grid. A component type can also be marked standalone, so it can exist as its own entry.
_Avoid_: Block type, element type

**Component**:
An instance of a component type embedded in an entry, with a key that stays stable across reordering and versions.
_Avoid_: Block, local block, inline block, element, widget

**Field**:
A named, typed value on a content type or component type.
_Avoid_: Property, attribute

**Reference**:
A typed pointer from a field to another entry.
_Avoid_: Link (for entry-to-entry pointers), relation, ContentReference, softlink

**Reference index**:
The record of every reference from every version and draft, with its field path, kept in the same transaction as
the write. It answers where-used and guards required references.
_Avoid_: Relations table, backlinks

**Stub**:
A reference as returned when it isn't selected: the target's id, type, title and URL, enough to render a link. An
asset stub adds what rendering the file needs.
_Avoid_: Shallow reference, preview object

**Plain object**:
A record embedded in a field with fields of its own but no type key, such as SEO metadata. Unlike a component, it
isn't polymorphic and has no key.
_Avoid_: Block, nested type, struct

**Content package**:
A NuGet package whose assembly declares a prefix and brings entry types and component types to a site's model, such as a
forms package's form and its inputs. The site's model names the package, may leave component types out
(`[ContentModel(Except = …)]`) and choose which sites allow a type (`[AllowedIn(typeof(…), typeof(Site)…)]`), and the
source generator reads the package's types from its compiled assembly together with the site's own, into one model. It
ships its labels in the package, and the site's own label for a key wins.
_Avoid_: Plugin, module, extension package, content pack

**Asset**:
An entry whose content is a binary file (image, video, document) plus its metadata, such as alt text.
_Avoid_: Media, file (for the entry)

**Blob**:
The immutable binary bytes behind an asset version, identified by their hash.
_Avoid_: File, attachment

**Term**:
An entry of a taxonomy type, such as a tag or a category, used to classify other entries. Terms can be nested.
_Avoid_: Taxonomy term table, keyword, label (for the entry)

**Computed value**:
A read-only stored field of an entry, computed from its fields by a `[Computed]` property when it is published, and
returned with its fields. It has a visibility, a permission or personal data only where it declares so itself, never from the fields it is
computed from.
_Avoid_: Derived field, virtual field, formula

**Computed input**:
A visible field a typed read keeps in its model only when a pending plan has not stored a new computed value yet (its
getter falls back to the model); it is trimmed from the returned document, and a field the reader isn't admitted to is
never named or read as an input.
_Avoid_: Model-only field

**Publish check**:
A content type's own C# validation (`IValidator<T>`) that runs in the publish transaction after the core's checks, on
the typed values a publish makes live (once per live language, or once without a language for a type without variants),
and refuses with `checkFailed`.
_Avoid_: Validator (for the core's field rules), hook, schema rule

**Starting content**:
The field values a new entry of a content type starts with, declared once per type in the model (`StartingContent<T>`)
and written into the manifest as `types[].startingContent`. `entries.create` applies it to the fields its input
leaves out; nothing else does (not plans, sync, copies, restores, added locales or existing entries).
_Avoid_: Template, default (a field's default is what an empty value is everywhere, not only at creation)

**Menu**:
A singleton holding an ordered tree of links that editors arrange for a site's navigation.
_Avoid_: Navigation item, menu item table

**Singleton**:
A content type that has exactly one entry per site, such as site settings or the footer.
_Avoid_: Global, settings page

## Locales and versions

**Locale**:
A language and region that content is written for, such as `en`, `nb-NO` or `de-CH`.
_Avoid_: Language branch, culture

**Variant**:
One locale's part of an entry, versioned and published independently of the entry's other locales.
_Avoid_: Translation, language branch

**Translation mode**:
The admin's way of editing a variant with another locale's value of each localized field shown read-only beside it.
_Avoid_: Side-by-side view, compare mode

**Fallback chain**:
The locales a site looks in, in order, when an entry read by id, in a listing or as a singleton isn't live in the
locale being read. `nb-NO → nb → en`. Nothing is copied; routes don't fall back.
_Avoid_: Language fallback, master language

**Reading chain**:
The locales a reference, link, asset, shared component, breadcrumb or count by a reference resolves in: the fallback
chain of the locale being read, then each of those locales' fallback chains in turn, each locale once (`nn → nb` and
`nb → en` give `nn, nb, en`). A document served from a fallback locale keeps its own fields in that locale.

**Invariant part**:
The part of an entry that holds the fields shared by all locales. It is versioned and published like a variant.
_Avoid_: Master language, origin locale, shared properties

**Version**:
An immutable snapshot of one variant or invariant part, made when it is published or when a draft is checkpointed.
_Avoid_: Revision, work id

**Checkpoint**:
A version copied from a draft (the shared draft or a changeset's): an explicit save, the time-bucketed autosave
history, or a review request. Kept for a retention period, except the last one before each publish.
_Avoid_: Snapshot, backup, revision

**Draft**:
The unpublished working state of one variant or invariant part: a set of changed fields over its published version.
_Avoid_: Working copy, pending draft, work version

**Shared draft**:
The one draft of a part that everyone edits by default, outside any changeset.
The admin's texts say **draft** (Norwegian: utkast).
_Avoid_: Common draft, latest version, personal draft

**Edit lease**:
A short, renewed hold on an entry's part in one layer (the shared draft or a changeset's drafts), so others see who is
editing. It covers the whole part or, as a **field claim**, one field. Others' writes get a `leasedBy` warning, or are
refused where leases are blocking. It can be taken over, which is recorded.
_Avoid_: Lock, checkout

**Field claim**:
An edit lease on one top-level field. A formatted text or a component list is one field. An open form takes it at the
first change in the field and gives it up when the person leaves the field.
_Avoid_: Field lock, reservation

**Presence**:
Who has an entry open in an editing form, or wrote to it through an agent within the last minute. It expires and is not
kept.
_Avoid_: Online status, activity

**Live stream**:
The feed of hints that tells an open admin what changed, where and by whom, without the content.
_Avoid_: Notifications, push, real-time sync

**Published version**:
The version of a variant or invariant part that the Query API currently serves.
_Avoid_: Live version, master version

**Original publish time**:
The time content brought in from elsewhere was first published there, given when its entry is created; the entry's
first publish records it as `firstPublishedAt` and `publishedAt` instead of its own moment. The event log keeps when it
really published.
_Avoid_: Backdate (except as the permission's name), import date

**Publish until**:
The time at which something published is taken down by itself. It is kept with what is published and stays through later publishes.
_Avoid_: Expiry date, end date, unpublish schedule

**Matched list**:
A localized component list marked `[Matched]` whose items are kept the same in every language an entry has, while each language has its own texts. Component lists and lists of plain objects inside a matched item are matched too; components inside rich text are not. A change of its items in one language is **carried** to the others. Manifest member: `matched`.
_Avoid_: Shared list, synced list, invariant list

**Invariant item field**:
A field of a component or of a plain object in a list, marked `[Invariant]`, whose value is the same in every language of the matched list that holds it and is carried like a move. Each language still keeps its own copy; it is not the invariant part. Manifest member: `matchedInvariant`.
_Avoid_: Shared field, invariant part (for an item field)

## Changes

**Changeset**:
A named set of forked drafts and structural changes, previewed and validated as a whole and published atomically,
now or at a scheduled time.
The admin's texts say **request** (Norwegian: forespørsel).
_Avoid_: Project, release, batch, branch, workspace

**Change**:
One item in a changeset: a draft of a variant or invariant part, or a structural action such as a move, unpublish
or delete.
_Avoid_: Changeset item, edit, operation (reserved for the operation catalog)

**Conflict marker**:
A note on a draft's field that published content changed the same field to a different value since the draft
changed it. It blocks publishing the draft until someone keeps the draft's value, takes the published one, or sets a
new one.
_Avoid_: Merge conflict (for the stored note), collision

**Future published state**:
What will be published once the scheduled changesets and end times come due, in order; at the same moment an end time
comes first, except when a changeset due then or earlier sets or clears it: the part stays up until that one publishes or fails.
Publishes and schedules are validated against it, so content operations can't break a scheduled changeset.
_Avoid_: Timeline, release plan

**Approval**:
A person's recorded consent that a changeset may be published, bound to the exact contents they reviewed (its content
hash). Any edit afterwards drops it. Only a person in a session with a recent step-up gives one; a schema plan is
approved the same way.
_Avoid_: Sign-off, seal

**Review**:
The step between writing a changeset and publishing it: a review request puts it `in_review`, and a person approves it
or rejects it (back to `open`, with a comment).
_Avoid_: Moderation, sign-off

**Comment**:
What a person wrote about an entry, a field or words in it, for somebody to act on, with replies. Open until a person
or the publish of the changeset it is **fixed in** resolves it. Beside the content, never in it ([15](docs/spec/15-comments.md)).
_Avoid_: Note, annotation, remark; the message on a review step is a review comment

**Approval page**:
The page of the review UI (`/admin/changesets/{id}`, served by the host) where a person reviews a changeset's diff,
steps up and approves or rejects it; the CLI and MCP open it and agents give its URL to the user. A schema plan has
one too (`/admin/schema/plans/{hash}`).
_Avoid_: Approval screen, sign-off page

**Admin**:
The editing surface the host serves at `/admin` (v2, [13](docs/spec/13-admin.md)): content, assets, changesets, people
and a person's settings, for editors who never open a terminal. A static bundle on the Authoring API, holding no rules;
it can do nothing the CLI and MCP can't.
_Avoid_: Back office, dashboard, CMS UI, editor (a role)

**Review UI**:
The review and approval part of the admin (`/admin/changesets`, the approval pages, schema plan approval), built in
v1 before the rest of the admin.
_Avoid_: Dashboard, back office

**Author** (of a changeset):
Anyone who wrote to a changeset's drafts or structural changes; an agent's writes count for the person it acts for.
With four-eyes, no author may approve it.
_Avoid_: Owner (who created it), contributor

**Step-up**:
Proving again, in a session, that it is the person: a passkey with user verification, or the identity provider's
multi-factor sign-in. Approving needs a recent one, and so does giving someone access from the admin.
_Avoid_: Re-login, MFA (one way to step up), sudo mode

**Plan**:
A portable file of intended changes, used to seed, import, migrate or move content between environments. When
applied, it becomes a changeset.
_Avoid_: Script, fixture, seed file

**Content migration**:
A deterministic change to every published entry of a content type, written as a plan into a migration changeset and
published like any other. It never rewrites versions.
_Avoid_: Data migration, backfill script

**Schema plan**:
The steps that take the database from the manifest it has applied to the code's manifest, each classified as
consumer-safe or breaking, and destructive or not.
_Avoid_: Migration (for the schema), sync

**Key history**:
The record, kept with every applied schema revision, of where stored values live: each earlier key of a type, a field
or an enum member, the field keys that were pruned, and the keys that went from one field, component type or enum member to another (with the revision,
and whose the values from before it are). Reads and writes go through it, so versions are never rewritten when keys change.
_Avoid_: Rename map (outside 04), alias table

**Retired**:
A field or content type that is still read and served, read-only and deprecated, until it is pruned. Pruning removes
its data from drafts and documents.
_Avoid_: Obsolete, hidden

## Sites and routing

**Site**:
A website served from the installation, with its locales, tree and settings, and per environment its origin and
preview address. Its id never changes; its **label** (`[Display]` on the site's class, translated like a type's) is the
name people see. An entry belongs to one site or to none (a **shared entry**, which every site may refer to). One
organisation's related sites share the model, users, media and deploys; unrelated tenants use separate installations.
_Avoid_: Application, channel, tenant

**Preview address** (a site's):
Where a site is previewed in one environment (`Aronia:Sites:{site}:PreviewUrl`, a locale's own with a host per locale):
a template with `{token}` where a preview token goes, by default the site's origin with the standard preview route.
The host builds every preview link from it.
_Avoid_: Preview URL setting, preview origin (for the whole template)

**Origin** (site origin):
Where a site is public in one environment: a scheme, a host and an optional port (`https://www.example.com`), from the
environment's configuration (`Aronia:Sites:{site}:Origin`), never from the database. Front ends build absolute URLs
(canonical links, sitemaps) from it. A site's **aliases** are other host names it answers on; a URL on one redirects
to the origin. A site with a **host per locale** (the `hostPerLocale` URL strategy) has an origin and aliases per
locale instead (`Aronia:Sites:{site}:Locales:{locale}:Origin`), and no locale in its paths. Elsewhere "alias" is an entry
alias (a path or URL naming an entry in operation input) or a field's deprecated name after a rename.
_Avoid_: Domain, base URL, site URL, hostname (for the whole origin)

**Page**:
An entry of a routable content type, so it has URLs in a site.
_Avoid_: Using "page" for non-routable content

**Route pattern**:
The rule, declared on a routable content type, that builds a page's path from its slug, its tree parent, its fields
or the paths of entries it references.
_Avoid_: URI format, permalink structure, route resolver

**Anchor**:
What a route that isn't a tree page's is stored relative to: a mount page, or a prefix of a route pattern that ends
in a segment taken from a referenced entry. Moving an anchor changes one row and adds one prefix redirect.
_Avoid_: Base path, route prefix (for the stored record)

**Mount page**:
The page, chosen in a site singleton, that a collection's routes are placed under. It is one kind of anchor.
_Avoid_: Listing page (as a routing concept), container page

**Tree**:
A site's hierarchy of the pages whose route pattern follows their parent.
_Avoid_: Hierarchy, page tree (as a separate concept), sitemap

**Drafted place**:
Where the shared draft's tree shows a tree page that isn't placed (never published, unpublished in every locale, or deleted): its parent and its sort key among its siblings. It lives apart from the page's drafts, lasts until publishing places the page, and publishing puts the page there. A changeset's places are its create and move changes.
_Avoid_: Draft position, pending placement

**Language sort key**:
The stored ASCII key `SortKeys.Of` makes from a title or text field in its locale (#497), compared as bytes to order by the language's alphabet. A tree page's **sort key** is different: its place among its siblings (`placements.sort_key`, see **Drafted place**).
_Avoid_: Sort key (for a field), collation, collation key

**Route**:
A published URL path in a site and locale that resolves to a page, either canonically or as a redirect.
_Avoid_: URL segment, slug (for the full path), path (for the stored record)

**Reserved address**:
A path that belongs to the CMS on a host name it shares with a site, such as `/admin`, so no page or redirect of that site
can have it.
_Avoid_: Blocked URL, system route, reserved slug

**Redirect**:
A route that sends a path elsewhere or answers that it is gone for good: kept from route history when a page's path
changes, or declared by an entry of the built-in `Redirect` type. A **prefix redirect** sends everything under a path
to the same rest under another one (what moving an anchor leaves behind).
_Avoid_: Rewrite, alias (for the stored record), 301 (as a noun)

**Gone**:
A path a manual `Redirect` entry declares gone for good with status 410 and no target: `resolve` answers
`{ kind: "gone", locale }` and a front end answers HTTP 410 with its not-found page. It is not the 404 with reason
`gone` that route history gives for a page that isn't live any more.
_Avoid_: Deleted, missing, not found

**Letter-case redirect**:
The redirect a path that matches nothing exactly answers when the same path folded with the invariant culture (a locale
prefix written as the site does) matches a page's or fallback route's address: a page answers a 301 to its canonical
address, and a fallback route keeps its mode (redirect mode the same status and target, canonical mode a 301 to the
fallback route's own address). A manual redirect, a 410 or an earlier address at the folded path answers as it does at
its own path, and a retry that would lead back to the asked path, or a prefix redirect whose target is at or below the
path as written, is a miss.
_Avoid_: Case-insensitive path, spelling redirect

**Slug**:
The localized URL segment a page contributes to its route: lowercase letters and digits, with `-` and `_` inside,
starting and ending with a letter or digit. `.` and upper case aren't allowed in a slug; an old URL with them is kept
with a redirect.
_Avoid_: URL segment, name in URL, SimpleAddress

## Published content

**Published document**:
The published, query-ready form of one entry in one locale (and one site, for site-scoped entries), as served to
websites. A **draft document** is the same form of an entry within one layer, used by preview.
_Avoid_: Delivery document, projection (for the individual document), cache entry

**Front end**:
What renders a site's entries as web pages. It reads published content, or a preview's stack, and holds no content rules.
Whether it runs beside the CMS or apart from it makes no difference to the content.
_Avoid_: Headed (for a front end running in the CMS's host), head, delivery app, theme

**Site-only host**:
A host that serves a site and nothing of the CMS, over the same database as the host that does. It changes no content and
does no background work.
_Avoid_: Delivery host, read replica (for the host), front-end server

**Template**:
What renders a page in a front end, one per routable content type. The project that `dotnet new` writes is the starter.
_Avoid_: View, page component, page controller, starter (for what renders a page)

**Component view**:
What renders a component in a front end, one per component type.
_Avoid_: View component, block template, partial

**Page endpoint**:
What a front end answers at a name below every page of a type (`/en/blog/feed.xml`): a feed, a fragment, JSON. It isn't a route:
nothing is stored, and a page at the same path comes first.
_Avoid_: Sub-route, sub-page, alternate template, page route

**Preview**:
Reading content as it would look with a stack published, using a preview token.
_Avoid_: Draft mode, edit mode

**Layer**:
The drafts that preview reads as one unit: either all shared drafts, or one changeset. Each layer has its own
materialised draft documents and draft routes.
_Avoid_: Overlay (for the stored unit), workspace, perspective

**Stack**:
An ordered set of layers read over published content. A preview token names one.
_Avoid_: Perspective, release stack

**Version overlay**:
What is published now, except a published changeset's entries, read at the versions that changeset published (its after side)
or at the versions those replaced (its before side). Preview reads one to compare a published changeset on its pages. It holds
no drafts and nobody edits it: it is stored per changeset, side, site and schema hash by the preview token that reads it and read
as a layer is. Addresses stay today's (a page the changeset took down keeps its last one). (ADR 0037).
_Avoid_: Snapshot, time travel, as-of preview (that is every changeset scheduled before a time)

**Stega mark**:
A field's address (`entryId:locale:path`) written in invisible characters at the end of a value in the admin's
preview, so the page's text maps back to its field without `editable()` attributes. *M17*.
_Avoid_: Watermark, steganography (for the feature), source map

**Search document**:
The full-text form of one published document (its title, its `[Searchable]` fields and the titles of the entries its
`[Searchable]` references lead to, weighted, in its locale's text-search configuration), kept by the search indexer
from the event log.
_Avoid_: Search index entry, FTS row

**Preset**:
A named image transform, declared in code (`[ImagePreset]` on the model class), that can be requested without a signature.
_Avoid_: Image style, rendition, crop

**Cache tag**:
A label on a Query API response naming what the response depends on, so a publish can invalidate exactly the
affected responses.
_Avoid_: Surrogate key (fine as the HTTP header's name)

**Transform policy**:
What image transform URLs may ask for without a signature: the presets, and the configured widths, formats and
qualities. Anything else is signed on the server.
_Avoid_: Allow-list (for the policy as a whole)

**Webhook**:
A URL Aronia posts signed messages to: each matching event (`events`), or the cache tags of each publish
(`revalidate`, which framework adapters and CDN purges consume). Each message to it is a delivery.
_Avoid_: Callback, hook, notification

**Job**:
Work declared in code (built-in maintenance, or the site's own) with a timeout, whether it is destructive and optionally
a schedule and a typed input, run by the worker's scheduler when due or when queued (by code, the CLI or the admin) and
recorded as job runs. Scheduled publishing and plan runs are not jobs.
_Avoid_: Task, cron, background service (for a job)

## Actors and access

**User**:
A person who can sign in: a built-in user (invited by email, signing in with a passkey or a password) or one who
signs in through an identity provider, or both. Keyed by their email (or a provider's subject without a trusted one);
invited until they first sign in, and disabled users sign in nowhere.
_Avoid_: Editor (a role, not a kind of user), account

**Identity provider**:
An OpenID Connect service people sign in through (Entra ID, Google, Okta, Keycloak), configured by name; its claims
can map to roles, which count only for a while after the person's last sign-in through it, and in the session it started, and it can create users at their first sign-in (just-in-time provisioning).
_Avoid_: IdP (in prose), SSO (for the provider), login provider

**Passkey**:
A WebAuthn credential a built-in user registers on a device or in a password manager, and signs in with.
_Avoid_: Security key (one kind of authenticator), FIDO key

**Invitation**:
An email with a single-use link that lets someone become a user: they register a passkey (or set a password) and get
the roles they were invited with. A recovery link is its counterpart for an existing user who lost their passkey.
_Avoid_: Signup, registration (for the email)

**Session**:
A person's signed-in browser on the host's own pages (sign-in, invitation, recovery, step-up and approval pages),
recorded with how and when they signed in and last stepped up. It never authenticates the APIs directly: the host's
pages get short-lived tokens bound to it.
_Avoid_: Connection (an OAuth client's consent), login

**Client**:
An application that acts for a user or for itself, such as the CLI, an MCP host like Claude, a CI pipeline or
a website.
_Avoid_: App, integration

**Actor**:
The combination of user and client behind an action, as recorded in the event log.
_Avoid_: Principal, author (for the recorded identity)

**Admin assistant**:
The optional agent built into the admin (M22): a person asks it in words, it does content work as their own client
(`aronia-assistant`) in a changeset per conversation, on a model the host configures, and the person publishes. Its
conversation lives in the browser tab; the host keeps only usage counts.
_Avoid_: Chat, copilot, AI (as a name for it), bot

**Conversation**:
The messages between a person and the admin assistant in one browser tab, sent with every turn and kept nowhere else.
Its lasting record is the changeset it wrote.
_Avoid_: Thread, session (a signed-in browser), chat history

**Pointed element**:
What a person picked on a previewed page for the admin assistant (Point, then a click on the page): an entry, its locale,
a field's path and the layer shown. The admin sends only that; the host reads the field's value as the person's
assistant and puts it in the next turn's context as structured data, never an image. *M22-C*.
_Avoid_: Selection, screenshot, target (a write's layer)

**Role**:
A named set of permissions that is granted to users.
_Avoid_: Group (fine for identity-provider groups that map to roles)

**Grant**:
The assignment of a role to a user, optionally limited to a site, a subtree, content types, locales or their own
entries. A site limit narrows what the role lets them read and change; the others narrow only what they change. Entries
of no site (shared entries) are their own place: a grant limited to a site never changes them, only a grant without a
site limit. Given in configuration, by hand, or by an identity provider's role mapping.
_Avoid_: ACL entry, access right

**Permission**:
A named right such as `content.publish`, bundled into roles. A field can require one of its own
(`[RequiresPermission]`).
_Avoid_: Privilege, capability

**Scope**:
A coarse right a token carries (`content:write`), picked when the token is issued. Effective rights are the user's
grants narrowed by the token's scopes.
_Avoid_: Claim (outside OAuth), permission (for scopes)

**Token**:
A secret that authenticates a client: a personal access token (`aru_`) or service token (`ars_`) on the Authoring
API, a read token (`arr_`) or preview token (`arp_`) on the Query API, an OAuth access token (`aro_`) for the MCP
server or the Authoring API, issued under a connection with a refresh token (`aror_`) or to a service client. Only a
hash is stored.
_Avoid_: API key, password

**Connection**:
A user's consent to an OAuth client (an MCP host such as Claude, or the `aronia` CLI signing in through the browser or
with a device code) for scopes on one resource, given on the consent page and stored as an authorization. Its tokens
hang from it (for the CLI, the agent token it minted too): revoking it, or reusing one of its codes or refresh tokens,
revokes them all. A later sign-in by the same client asking for no more than it covers reuses it without asking again.
_Avoid_: Session, integration, grant (a role assignment)

**Service client**:
A client registered by an administrator for CI or a service, with a secret, roles and scopes: it gets short-lived
OAuth access tokens with the client credentials grant and acts as a service, never as a user. Its long-lived
counterpart is a service token.
_Avoid_: Application, machine user, API key

**Visibility**:
Who may read an entry, or a field, through the Query API: everyone, signed-in visitors, or named visibility groups.
An entry's visibility is part of its content: drafted, reviewed and published like the rest of it, and the same in
every locale and site. A field's is declared in the model.
_Avoid_: Audience, access level, permission (for reading published content)

**Visibility group**:
A named set of site visitors, declared in the model, that visibility can name. A read token or the front end says which
groups a reader is in; Aronia doesn't keep the visitors themselves.
_Avoid_: Member group, role (an authoring concept), audience

**Environment**:
A deployment of the system with its own database and a declared kind: development, test, staging or production.
_Avoid_: Stage, instance

**Restored mode**:
How a host runs against a database that another environment stamped (a copy of production restored on a laptop):
jobs, webhooks and outbound integrations stay off until an operator adopts the database as this environment's.
_Avoid_: Safe mode, read-only mode

**Environment sync**:
Bringing content from one environment into another: `sync pull` follows a source environment's change feed into a
changeset on the target, `sync push` sends a lower environment's changes to a target as a changeset there.
_Avoid_: Replication, migration (for content copies)

## Statistics

**View**:
A person's browser showing a published page of the site, counted for the page's entry and locale. A total per day; who it was is never known.
_Avoid_: Page view, hit, visit, visitor, impression

**Entrance**:
A view that began a visit to the site: the first of a page load, from an address outside the site or from none.
_Avoid_: Session, landing, visit

**Fetch**:
A request for a page by a client that identifies as a known bot, such as an AI search engine's. It says nothing about whether the page was used or cited.
_Avoid_: AI view, AI visibility, crawl, hit

**Finding**:
Something the statistics show that a person can act on, such as a search that finds nothing or an address that doesn't exist, with its count. It can be
dismissed for a site.
_Avoid_: Insight, alert, recommendation, issue

## Forms

**Form**:
An entry that asks a site's visitors for something, such as a contact form. What it asks is its form inputs. The page
where an editor changes an entry is **the editor's form** wherever the two could be confused.
_Avoid_: Survey, form type (each form is content, not a type)

**Form input**:
A component in a form that asks for one thing, such as an email address or a choice.
_Avoid_: Form field (a field is a value on a content type), question, control, element

**Submission**:
What one visitor sent with one form, kept for a limited time. It isn't an entry: it has no drafts, versions or
published state.
_Avoid_: Response, record, entry (for what a visitor sent)

**Form recipient**:
Someone who gets a form's submissions by email. It is kept beside the submissions and isn't part of the form's content.
_Avoid_: Subscriber, form owner

**Answer**:
The value a submission holds for one form input.
_Avoid_: Field value, response

## The system

**Storage provider**:
The package that keeps everything Aronia stores in a database, behind one contract: Postgres, the reference, or SQLite, for a small site in one
process. Files (blobs) are kept by a blob store.
_Avoid_: Driver, backend, dialect, database adapter

**Operation**:
A named management action defined once in the operation catalog, such as `entries.update` or `changesets.publish`,
and exposed through every surface.
_Avoid_: Command (except for the CLI's commands), endpoint, tool (except for MCP's tools)

**Admin extension**:
A script, from a package or the host's own project, that the host registers and the admin loads into its page, such as one with an editor for a
field. It can do what the signed-in person can, and holds no rules.
_Avoid_: Plugin, add-on, widget

**Admin section**:
The place an admin extension adds in the admin at `/admin/{extension}`, with its own pages drawn by the extension's component. The host
declares its titles, icon and the operations that show it. It has no built-in page to fall back to.
_Avoid_: Plugin page, module, tab

**Event**:
An immutable record in the event log of something that happened, with its actor.
_Avoid_: Audit entry, activity, notification

**Event handler**:
The site's own code that reacts to events after they commit, declared with the event types it handles and keeping its
own place (a consumer's cursor) in the event log. It never runs before a write and can't change one; slow work goes
into a job it queues. The core's search indexer and webhook dispatch are consumers, not event handlers.
_Avoid_: Hook, subscriber, listener, notification

**Document source**:
Which document a webhook delivery of an event type carries with `include: document`: the published document, the
draft in the event's layer, or none. The webhook's reader (who last saved its settings) is whose rights read it.
_Avoid_: Snapshot, embed

**Parked event**:
An event an event handler failed on after its last attempt, set aside for that handler (with the error) so it can move
on; replayed or left by a person.
_Avoid_: Dead letter (deliveries are dead; events are parked)

**Retention class**:
How long the event log keeps an event type: `draft` events for 90 days, `audit` events forever.
_Avoid_: TTL, log level

**Query API**:
The read-only API websites and apps use to read published content, or a preview, over REST or (from v1) GraphQL.
_Avoid_: Delivery API, content delivery API, public API

**Typed projection**:
The read a typed query's `.Select(selector)` makes: each entry yields the selector's value and its published document
cut to the fields the selector reads. A computed value is read from what was published (or, for a new computed property
under a pending plan, evaluated from the fields the reader sees); a hidden field is never read.
_Avoid_: Projection (for a document)

**Trusted document**:
A GraphQL document a front end registered with the host before its deploy (`graphql.registerDocuments`), named by the
SHA-256 of its text; in production the Query API runs a front end's GraphQL only by such an id, so a GET is cacheable.
_Avoid_: Persisted query, operation (for the stored document), allow-list

**Authoring API**:
The API through which people, agents and tools read drafts and make every change: content, changesets, schema, access.
_Avoid_: Management API, admin API

**Change feed**:
The ordered stream of published changes that a client can follow from a cursor.
_Avoid_: Sync API, delta API

**Dry run**:
An operation run for real in a transaction that is rolled back, returning the result the real call would.
_Avoid_: Simulation, preview (preview is reading drafts)

**Confirm token**:
A single-use token a dry run returns, bound to the actor, the operation, its input and the state the dry run read;
the real call carries it to confirm exactly what was shown. A confirmation, never a boundary.
_Avoid_: Approval (that needs a person), seal

**Idempotency key**:
A client-chosen key on a write: a retry with the same key and input gets the stored result (without a
secret shown once) instead of running again.
_Avoid_: Request id, nonce

**Run**:
A long-running operation's progress and result, polled at `runs/{id}`; a large plan applies as one, in chunks.
_Avoid_: Job (jobs are scheduled platform work), task

**Refusal**:
A typed, deliberate rejection by a safety rule. A caller must not try to get around one.
_Avoid_: Error (for refusals), forbidden
