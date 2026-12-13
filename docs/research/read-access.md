# Read access to published content in other CMSs

Research for designing who may read Aronia's published content ([09](../spec/09-security.md#who-can-read-published-content)):
entries for members only, fields hidden from public readers, delivery credentials, visitors, and what restriction does to
listings, references, search, webhooks, assets and caching. Fifteen CMSs, read from their own docs and source in December
2026. Every claim carries its source; "Unconfirmed:" marks what no primary source settled.

## Synthesis

### Where the restriction lives

Three places, and most CMSs pick one:

| Lives in | CMSs | Takes effect | Granularity |
|---|---|---|---|
| **The credential** (what a key may read) | Contentful (environment), Prismic and Kontent.ai (repository or environment), Storyblok (folders and items, paid app), DatoCMS (models), Craft (schema per token), Hygraph (model, locale, stage, `where` condition) | At once (configuration) | Whole API down to a model; Storyblok and Hygraph reach items |
| **An ACL on the item or tree** | Umbraco (Public Access: members or groups per node, inherited), Optimizely (per-item ACL, inherited), WordPress (`private` status, per-post password), Drupal (node grants) | At once; stored outside content versions (Umbraco, Optimizely, Drupal) | Item, inherited down the tree |
| **A rule over content fields** | Payload (`access.read` returns a `where`), Directus (policy filter rules), Sanity (GROQ-filtered roles, Enterprise), Hygraph (conditions) | Through publishing: the flag is content, so it changes when the item is published | Item |

- **Visibility as an editor-facing property of an item** is rare. Only Umbraco (Public Access), Optimizely (ACL) and WordPress
  (visibility: public, private, password) give editors a per-item control without code. All three store it **outside the
  content's versions**, so it is instant and can't be staged, reviewed or scheduled with the content. Everywhere else it is a
  developer's rule over a field an editor sets, so it does go through publishing.
- **Inheritance down the tree** is what the two enterprise .NET CMSs (Umbraco, Optimizely) do: protect a section and its pages
  follow. Umbraco walks the path per request; its index has to be rebuilt for every protected node on each change.

### Field-level restriction

- **Schema-wide hiding from delivery** is common and cheap: Contentful's "Omit from API response", Strapi's `private: true`,
  Drupal's disabled fields, Optimizely Graph's include list. The field exists only on the management side.
- **Per-reader field rules** exist only where readers are users with roles: Directus (field permissions per policy), Payload
  (field `access.read`, boolean), Drupal (`hook_entity_field_access`, Field Permissions), Craft (field layout conditions, for
  user tokens only), WPGraphQL (restricted objects expose an allow-list of fields).
- **None** of Contentful, Sanity, Storyblok, Hygraph (promised since 2021), DatoCMS, Prismic, Umbraco or Kontent.ai has one.
  Their advice is a separate model or type with its own permission, or keeping the secret out of the CMS.
- How a hidden field shows: **omitted** (Drupal, Payload, Directus) or **`null`** (Directus on conflicting policies,
  WPGraphQL, Craft). Directus warns that clients "must treat `null` as both a value and an indication of restricted
  permissions". Payload makes every field with a read rule nullable in GraphQL.

### Credentials and visitors

- **Universal:** the published, public read credential is browser-safe or unnecessary. Anything that unlocks more (drafts,
  private content) is a server secret. Sanity: with a read token in the browser "the whole dataset will in effect be made public".
- **Most have no visitors.** Contentful, Sanity, Storyblok, Hygraph, DatoCMS, Prismic and Kontent.ai leave sign-in to the front
  end, which picks a server-held token per audience. Storyblok's scoped tokens per audience and Optimizely Graph's
  `cg-username`/`cg-roles` headers (a back end holding the secret asserts who the visitor is) are the most developed forms.
- **CMSs with members or users** (Umbraco, Strapi, Payload, Directus, Drupal, WordPress, Craft 5.12+) authenticate the visitor
  themselves and map them to roles or groups. Umbraco's Delivery API runs its own OAuth server for members.
- Aronia today is the server-held-token model (a read token per audience, with groups), plus Razor's `VisitorGroups` hook, which is the Optimizely
  Graph model in process.

### Restricted items elsewhere

- **Listings** omit restricted items everywhere. Drupal says so in `meta.omitted`; Umbraco's `total` counts only visible items.
- **A direct read** is 404 (Payload with a `where` rule, Aronia today), 403 (Directus, which doesn't reveal existence; Drupal)
  or 401 then 403 (Umbraco, WordPress, which reveals existence). Drupal can return a label-only object.
- **References** are the common leak:
  - Umbraco's CVE-2026-69197 (High): pickers and `?expand` leaked protected nodes' properties.
  - Payload keeps the raw id ("ids are visible regardless of access controls").
  - Drupal's relationship identifiers aren't filtered.
  - Sanity's role filters "can't follow references".
  - Umbraco now keeps a stub (name, route, id) on purpose, so the front end can send a visitor to sign in.
- **Webhooks** either carry ids only (Storyblok, Prismic, Kontent.ai, Optimizely Graph, Umbraco's "Minimal") or send whole
  documents whatever the read rules (Strapi, Hygraph, DatoCMS, Umbraco's legacy payload).
- **Search** has to apply the same filter, and lags when indexed. Drupal's Search API warns that unpublished content leaks
  until re-indexed; Umbraco's index is eventually consistent after an access change.
- **Sitemaps:** WordPress's core sitemaps list password-protected posts.

### Assets are the universal hole

Media are public by URL in Sanity (even in a private dataset), Prismic, DatoCMS, Strapi's Content API and Contentful (unless
embargoed). Protection is always signed, expiring URLs made server-side: Contentful's embargoed assets (per space, at most
48 h, not revocable), Storyblok's private assets (a week by default), Sanity's Media Library (CDN copies up to 30 days),
Payload's access control on files. Nobody ties an asset's protection to the entry that uses it.

### Caching

- Credentialed reads are kept apart from public ones. Sanity, Storyblok and Craft segment the cache by token. Umbraco skips
  the output cache for any request with credentials and never stores a response containing a protected item. Optimizely
  says to "Never cache" authentication-dependent content and to mark it `private`. Directus sends `public` without a role
  and `private` with one.
- Craft's caveat: a time-based status change emits no event, so nothing is invalidated when content goes live or expires.

### GraphQL

- **Persisted or trusted queries are never access control.** WPGraphQL's allow-list and Optimizely's cached templates
  restrict query shapes, cost or latency, not data. Aronia's trusted documents are the same.
- **Schemas per credential:** DatoCMS (pruned per role; querying a hidden model is a validation error), Directus (per user),
  Craft (per token). The others have **one schema** with nulls or omissions: WPGraphQL, Sanity (public introspection),
  Hygraph, Payload. Directus declined one schema for all because introspection would expose the model.

### What looks like best practice

1. **Enforce in the engine, on every path.** References, expansion, search, counts, feeds and webhooks are where the leaks
   were (Umbraco's CVE, Drupal's SA-2021-010 and SA-2018-081, WordPress's private attachments and terms).
2. **Filters aren't access control** (Drupal), and **every public permission is world-readable** (Directus).
3. **Keep public and restricted caches apart by construction**: by credential in the cache key, or not cached.
4. **Secrets don't belong in content** (Optimizely, Sanity, Contentful): a field rule protects against readers, not editors,
   exports, webhooks, sync or backups.
5. **Protect files separately, with signed, short-lived URLs.**

### Clear mistakes seen

- Restriction stored outside the content's history (Umbraco, Optimizely): can't be reviewed, staged or scheduled, and index
  and cache invalidation trail it.
- A super-user credential that leaks everything when a header is forgotten (Optimizely Graph's HMAC without RBAC headers).
- Local or in-process reads that skip access by default (Payload's Local API).
- `null` that means both "empty" and "hidden".
- Webhook bodies that ignore read rules.

---

The per-CMS notes follow, in five groups.

## Read access to published content: Contentful, Sanity, Strapi

Pages fetched 2026-12-13. "Unconfirmed:" marks a claim I could not find in a primary source.

### Contentful

#### 1. Item-level
- None for delivery. A Content Delivery API (CDA) key gives "read-only access to one or more environments" ([auth](https://contentful.com/developers/docs/references/authentication.md)). The API-key reference documents no scoping other than environments ([CMA api-keys](https://contentful.com/developers/docs/references/content-management-api/api-keys.md)). Nothing marks an entry as members-only. Publishing is the only gate: the CDA serves published content, and the Preview API serves "the latest drafts" ([CPA](https://contentful.com/developers/docs/references/content-preview-api.md)).
- Custom roles can limit read access by content type, by tag (`metadata.tags.sys.id`) and to "a subset of entities and assets" ([roles via API](https://contentful.com/developers/docs/tutorials/general/roles-via-api.md)). They govern users in the web app and the Management API (CMA). Unconfirmed: that roles have no effect on CDA reads. No page says so explicitly, but CDA auth uses an API key with no user identity.
- Assets only: **embargoed assets** protect asset *files* behind signed URLs. They are set per space, "as opposed to an individual asset-level" ([FAQ](https://www.contentful.com/help/media/embargoed-assets/embargoed-assets-faqs/)). The mode is either all assets or only unpublished ones ([getting started](https://contentful.com/developers/docs/tutorials/general/embargoed-assets-getting-started.md)). Only on specific plans (same page).

#### 2. Field-level
- Schema-wide only: a field marked **"Omit from API response"** (`omitted`) "cannot be fetched by the Content Delivery API or the Content Preview API" ([help](https://contentful.com/help/fields/disable-field-in-response)). It is "only … present on the Content Management API" ([changelog](https://www.contentful.com/developers/changelog/field-omission-backend-changes/)). It hides the field from every delivery reader. The docs mention no per-key or per-reader option.
- Role `paths` constraints are for the update action only ([roles via API](https://contentful.com/developers/docs/tutorials/general/roles-via-api.md)). They don't restrict delivery reads.

#### 3. Delivery credentials
- Each CDA key has a paired Content Preview API (CPA) token: "When you create a CDA key, the corresponding CPA key will be created" ([CMA api-keys](https://contentful.com/developers/docs/references/content-management-api/api-keys.md)). "Your production access tokens will not work with the Preview API". The separate token "helps prevent accidentally leaking unpublished content" ([CPA](https://contentful.com/developers/docs/references/content-preview-api.md)).
- Scoped to environments (and aliases). A request to an environment the key isn't enabled for "will return a 404 HTTP status" ([multiple environments](https://contentful.com/developers/docs/concepts/multiple-environments.md)). GraphQL returns `UNKNOWN_ENVIRONMENT` instead ([GraphQL errors](https://contentful.com/developers/docs/references/graphql/graphql-errors.md)). Keys aren't scoped by locale, content type or field ([CMA api-keys](https://contentful.com/developers/docs/references/content-management-api/api-keys.md)).
- Browser use: no page says "safe for browsers". The embargoed-assets guide says "keep your API access tokens private" and warns that "Exposing your CDA access token allows anyone to fetch an asset key and sign embargoed asset URLs" ([getting started](https://contentful.com/developers/docs/tutorials/general/embargoed-assets-getting-started.md)). Unconfirmed: any general official guidance on shipping CDA tokens to browsers.

#### 4. Visitor auth
- No end users or members. For embargoed assets, the identity provider and authorization service "are implementation-dependent", so the customer builds them ([getting started](https://contentful.com/developers/docs/tutorials/general/embargoed-assets-getting-started.md)). The front end authenticates visitors itself and calls the CDA with its key, or signs asset URLs server-side with an asset key.

#### 5. Listings, links, search, feeds
- Unpublished linked items: in REST, "the item will not appear in the `includes` array" and an `unresolvableLink` error goes in `errors` (`sys.id: notResolvable`) ([links concept](https://contentful.com/developers/docs/concepts/links.md)). In GraphQL, "a `null` value is returned on that field", with `UNRESOLVABLE_LINK` ([GraphQL errors](https://contentful.com/developers/docs/references/graphql/graphql-errors.md)). Because keys have no item-level scoping, the only "restricted" state is unpublished.
- Sync API: deletions arrive as `DeletedEntry`/`DeletedAsset` with no content. "Sync contains content from all environments" ([sync](https://contentful.com/developers/docs/references/content-delivery-api/synchronization.md)). Unconfirmed: how an unpublish shows in sync.
- Search and sitemaps: no read restriction applies, so not applicable.

#### 6. Caching
- The CDA is served from a CDN. "There are no limits enforced on requests that hit our CDN cache" ([CDA overview](https://contentful.com/developers/docs/references/content-delivery-api/overview.md)). Advanced caching (Premium) serves stale data for the first minute after a publish while refreshing in the background ([advanced caching](https://contentful.com/developers/docs/platform/advanced-caching.md)).
- Non-master aliases are "neither cached, nor covered by Contentful SLAs" (search-result snippet of [environment aliases](https://contentful.com/developers/docs/concepts/environment-aliases.md); the page itself was not fetched).
- Embargoed assets: signed URLs last at most 48 hours, and "no mechanism to revoke generated asset keys or signed URLs" exists. Assets uploaded before full enablement can stay on the public CDN for up to 48 hours ([getting started](https://contentful.com/developers/docs/tutorials/general/embargoed-assets-getting-started.md)).
- Unconfirmed: cache keys by token, cache tags, and `Vary`.

#### 7. GraphQL
- Automatic persisted queries (APQ) raise the 8 KB query limit to 16 KB (Premium) and cache the query text ([APQ](https://contentful.com/developers/docs/references/graphql/automatic-persisted-queries.md)). They play no role in access control or allow-listing (same page).
- The schema is "generated at request time" from the space ([GraphQL overview](https://contentful.com/developers/docs/references/graphql/overview.md)). Preview needs the preview token, or reads fail with `ACCESS_TOKEN_INVALID` (same page). No per-role schemas are documented.

#### 8. Pitfalls
- Embargoed assets "are not environment-aware". An asset unpublished in master but published under the same ID in another environment "will be available through unsigned, public asset URLs" ([FAQ](https://www.contentful.com/help/media/embargoed-assets/embargoed-assets-faqs/)).
- When appending transform parameters to a signed URL, use `&` rather than `?` so the signature stays valid ([getting started](https://contentful.com/developers/docs/tutorials/general/embargoed-assets-getting-started.md)).
- Leaked keys: use separate tokens per environment so you can "revoke them individually" ([auth](https://contentful.com/developers/docs/references/authentication.md)).

- **Takeaway:** Contentful has no read authorization for delivery. Anything published is readable by anyone holding the environment's key. Restricted content needs a separate environment or space, or a server that filters, and only files get real protection (embargoed assets, per space).

### Sanity

#### 1. Item-level
- Per dataset: public (anyone can query) or private ("only authenticated users or requests with authorization tokens") ([keeping your data safe](https://www.sanity.io/docs/content-lake/keeping-your-data-safe)).
- Within a public dataset, an unauthenticated request "can only read documents whose `_id` contains no dot". That excludes drafts and release versions "whatever perspective the request asks for" ([.md](https://www.sanity.io/docs/content-lake/keeping-your-data-safe.md)). Unconfirmed: the docs don't say whether custom dotted IDs work as a deliberate way to hide published content.
- Per document, by role (Enterprise): custom roles with **content resources** whose GROQ filter narrows `read`/`create`/`update` (`sanity.document.filter`, `sanity.document.filter.mode`). Roles can apply to users and robot tokens (`appliesToRobots`) ([Access API guide](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md), [roles concepts](https://www.sanity.io/docs/content-lake/roles-concepts.md)). "Filters are evaluated per document per caller" ([Access API guide](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md)). An editor can mark an item through a field the filter reads, e.g. `identity() in allowedEditors` ([restrict access guide](https://www.sanity.io/docs/developer-guides/restrict-access-to-specific-documents)).
- Drafted or instant: role definitions take effect at once. Unconfirmed: whether a filter field such as `membersOnly` takes effect only on publish. The filter is evaluated per document, and drafts are separate documents, so that is likely, but it isn't documented.

#### 2. Field-level
- None. The Access API guide has "no dedicated field-level filtering mechanism" ([Access API guide](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md)). The Studio's `hidden` option "is not a permission boundary" ([restrict access guide](https://www.sanity.io/docs/developer-guides/restrict-access-to-specific-documents)).

#### 3. Delivery credentials
- Public datasets need no credential. Private datasets need a robot (API) token or a user token ([keeping your data safe](https://www.sanity.io/docs/content-lake/keeping-your-data-safe)). Tokens carry roles, built-in or custom. Custom roles can be scoped by dataset (`params.dataset`) and by GROQ filter ([Access API guide](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md)). Tokens can have an IP allowlist ([.md](https://www.sanity.io/docs/content-lake/keeping-your-data-safe.md)).
- Not for browsers: "Configuring the Sanity client with an access token should generally be avoided for browser-side JavaScript". With a read token, "the whole dataset will in effect be made public" ([keeping your data safe](https://www.sanity.io/docs/content-lake/keeping-your-data-safe)).
- Perspectives: `published` is the default from API version v2025-02-19 (it was `raw` before). `raw` and `drafts` expose unpublished content to authenticated readers ([perspectives](https://www.sanity.io/docs/content-lake/perspectives)).

#### 4. Visitor auth
- No site visitors as members. Users are project members, and tokens are project credentials ([roles concepts](https://www.sanity.io/docs/content-lake/roles-concepts.md)). For visitor-gated content, the front end or a proxy authenticates visitors and queries with a server-side token. The docs recommend a proxy or cloud function for user-submitted data ([keeping your data safe](https://www.sanity.io/docs/content-lake/keeping-your-data-safe)). Unconfirmed: any official pattern that maps visitor JWT claims to roles.

#### 5. Listings, links, search, feeds
- Restricted documents: a private dataset queried without auth returns "an HTTP 200 with an empty result instead of an error" ([API CDN](https://www.sanity.io/docs/content-lake/api-cdn)). Filtered roles return only matching documents, e.g. a query "returns only articles where the user is in assignees" ([Access API guide](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md)). So items are omitted, with no 403.
- References: for cross-dataset references, a reader without access to the target "see[s] the reference without its content" (search-result summary of [cross-dataset references](https://www.sanity.io/docs/studio/cross-dataset-references); the page itself was not fetched). Unconfirmed: that a same-dataset `->` to an unreadable document yields `null`. Role filters "can't follow references", and the docs warn about reference leakage ([Access API guide](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md)).
- Aggregates: anyone holding the token "can run any GROQ query over everything the token can read, including aggregations such as `count()`" ([.md](https://www.sanity.io/docs/content-lake/keeping-your-data-safe.md)).
- Webhooks: drafts and versions are ignored by default. With an empty projection the payload is the whole document after the change ([webhooks](https://www.sanity.io/docs/content-lake/webhooks)). Unconfirmed: whether webhooks honour roles or dataset privacy (the page doesn't say).

#### 6. Caching
- The API CDN (`apicdn.sanity.io`) caches authenticated requests. "Caching is segmented for each unique authentication token". Tokens must go in the `Authorization` header, and "Cookies are ignored". The global CDN layer does not cache private datasets ([API CDN](https://www.sanity.io/docs/content-lake/api-cdn)). The keeping-your-data-safe page says private datasets are cached "with your access token as the key" ([keeping your data safe](https://www.sanity.io/docs/content-lake/keeping-your-data-safe)).
- Cache tags: query responses carry `syncTags`, which the Live Content API invalidates. next-sanity maps them to Next.js cache tags ([sync tags](https://www.sanity.io/docs/content-lake/sync-tags), [Next.js caching](https://www.sanity.io/docs/nextjs/caching-and-revalidation-in-nextjs); search-result summaries, pages not fetched).
- Assets: "Assets stored in a dataset are public on the asset CDN, even when the dataset is private" ([keeping your data safe](https://www.sanity.io/docs/content-lake/keeping-your-data-safe)). Media Library private assets need signed URLs. Signing happens server-side, and the CDN may serve cached copies for up to 30 days after an asset is switched to private ([asset visibility](https://www.sanity.io/docs/media-library/asset-visibility); search-result summary).

#### 7. GraphQL
- GraphQL "has the same rules as the GROQ API — dataset visibility is respected". There is one schema per deployment (`id`, `tag`, `workspace`). "your GraphQL schema is public, so all types and fields will be introspectable by anonymous users" ([GraphQL](https://www.sanity.io/docs/content-lake/graphql.md)). The docs mention no persisted or trusted queries and no per-role schemas.

#### 8. Pitfalls
- "Permissions are additive": a token that also holds Viewer or Editor bypasses a restrictive content resource ([.md](https://www.sanity.io/docs/content-lake/keeping-your-data-safe.md)).
- A private dataset doesn't protect asset files, and a leaked token is "forever lost" ([keeping your data safe](https://www.sanity.io/docs/content-lake/keeping-your-data-safe)).
- Reference leakage and filter limits: no joins, subqueries or reference traversal in filters ([Access API guide](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md), [roles concepts](https://www.sanity.io/docs/content-lake/roles-concepts.md)).

- **Takeaway:** Sanity has real document-level read filtering through GROQ-filtered roles, but only on Enterprise, only on tokens, and only per document, never per field. Visitors never get identities, so a server picks the token, and the CDN keys its cache by token.

### Strapi

#### 1. Item-level
- No per-entry flag. Users & Permissions roles grant actions per content type. Unauthenticated requests get the **Public** role, and logged-in end users get **Authenticated** or a custom role ([users-permissions](https://docs.strapi.io/cms/features/users-permissions)). Per-item rules need code: route **policies** run "before it reaches the controller" and block a request by returning `false` ([policies](https://docs.strapi.io/cms/backend-customization/policies)). Unconfirmed: any built-in filtering of list results by ownership or by a field.
- Draft & Publish: the default read is `published`, and `?status=draft` returns drafts ([status](https://docs.strapi.io/cms/api/rest/status)). Unconfirmed: whether reading drafts needs any permission beyond `find`. The page names none.

#### 2. Field-level
- Schema-wide: `private: true` on an attribute means "the attribute will be removed from the server response". `options.privateAttributes` and the global `privateAttributes` do the same ([models](https://docs.strapi.io/cms/backend-customization/models)). There are no per-role field permissions in Users & Permissions ([users-permissions](https://docs.strapi.io/cms/features/users-permissions)).
- GraphQL can disable a field's output, input or filters ([GraphQL plugin](https://docs.strapi.io/cms/plugins/graphql)). Unconfirmed: that GraphQL drops `private` attributes (the page doesn't say).

#### 3. Delivery credentials
- API tokens can be Read-only (`find`/`findOne` only), Full access or Custom (per content type and action). They last 7, 30 or 90 days, or unlimited. The docs advise "Prefer read-only tokens for public access" and keeping tokens in a secrets manager ([API tokens](https://docs.strapi.io/cms/features/api-tokens)). Tokens can't be scoped by locale or field (same page). Unconfirmed: which wins when a request carries both an API token and an end-user JWT.

#### 4. Visitor auth
- Strapi has built-in end users: "End-users are the users who consume the content", separate from admins. Logging in or registering returns a `jwt`, which the front end sends as a Bearer token. JWTs last 30 days by default in `legacy-support` mode; `refresh` mode gives 10-minute access tokens plus refresh tokens, optionally in an `httpOnly` cookie. Self-registration gets the `authenticated` role ([users-permissions](https://docs.strapi.io/cms/features/users-permissions)). Visitors map to access by role. Policies can read `policyContext.state.user` ([policies](https://docs.strapi.io/cms/backend-customization/policies)).

#### 5. Listings, links, search, feeds
- A role with no `find` permission gets a 403 on the whole endpoint. Unconfirmed: the exact status; the docs above don't state it.
- Relations: "The `find` permission must be enabled for the content-types that are being populated". "If a role does not have access to a content-type, the content-type will not be populated". Populated relations come back as full objects ([populate](https://docs.strapi.io/cms/api/rest/populate-select)).
- Webhooks send "the whole entry, with all its relations, media, components, and dynamic zones populated", regardless of roles. "Private fields are not sent in the payload". "Webhooks will not work for the User content-type" ([webhooks](https://docs.strapi.io/cms/backend-customization/webhooks)).
- Media: with a private upload provider (`isPrivate()`), "Only Content Manager assets will be signed" and "the content API will not provide any signed URLs" ([providers](https://docs.strapi.io/cms/configurations/media-library-providers)). For S3, "If you are using a CDN, the URLs will not be signed" ([S3](https://docs.strapi.io/cms/configurations/media-library-providers/amazon-s3)).
- Search and sitemaps: Strapi has no built-in feature for either, so not applicable.

#### 6. Caching
- Not applicable to core Strapi: it is self-hosted with no built-in CDN. Unconfirmed: any official guidance on cache tags or `Vary` for authenticated Content API reads.

#### 7. GraphQL
- GraphQL uses the same permissions (Users & Permissions or API tokens) per resolver. shadowCRUD lets you disable types, actions or fields. `depthLimit` has no default, and `maxLimit` defaults to unlimited. "disabling the GraphQL Sandbox and the introspection query is strongly recommended" in production ([GraphQL plugin](https://docs.strapi.io/cms/plugins/graphql)). The docs mention no persisted queries or allow-listing and no per-role schemas (same page).

#### 8. Pitfalls
- "In production, always use explicit population instead of wildcards like `populate=*`" ([populate](https://docs.strapi.io/cms/api/rest/populate-select)).
- "Setting JWT expiry for more than 30 days is not recommended" ([users-permissions](https://docs.strapi.io/cms/features/users-permissions)).
- Webhooks ship fully populated entries, so the receiver sees content its readers might not ([webhooks](https://docs.strapi.io/cms/backend-customization/webhooks)).
- Strapi Cloud's default upload provider "does not support private files" (search-result summary of [Strapi support](https://support.strapi.io/articles/1946331941-using-a-custom-upload-provider-with-strapi-cloud); the page itself was not fetched).

- **Takeaway:** Strapi is the only one of the three with built-in end users. Visitors carry JWTs and get roles, but access is per content type and action only. Per-item rules mean writing policies or controllers, field hiding is schema-wide (`private`), and populated relations follow `find` permission on the target type.

## Read access to published content: Payload, Directus, Storyblok

Sources fetched 2026-12-13. "Unconfirmed:" marks claims I could not verify in a primary source.

### Payload

#### 1. Item-level
- Access is code, not an editor toggle. A collection's `access.read` returns either a boolean or a Where query that "limit[s] the Documents to only those that match the constraint". The docs' example gives guests `{ isPublic: { equals: true } }` and assumes an `isPublic` checkbox field ([collection access](https://payloadcms.com/docs/access-control/collections)). So "members-only" is a field the editor sets, plus a rule the developer writes.
- Because the rule filters on a document field, a member flag set in a draft only takes effect on publish. `find`/`findByID` without `draft: true` read the published document from the main collection ([drafts](https://payloadcms.com/docs/versions/drafts)). The rule itself changes on deploy.
- The default rule needs only a logged-in user. Payload's default "returns true only if a user is present on the request" ([overview](https://payloadcms.com/docs/access-control/overview)).
- Drafts are not hidden on their own: "the `draft` argument on its own will not restrict documents with `_status: 'draft'`". The recommended rule is `{ _status: { equals: 'published' } }` for anonymous readers ([drafts](https://payloadcms.com/docs/versions/drafts)). `readVersions` controls version history separately ([collection access](https://payloadcms.com/docs/access-control/collections)).

#### 2. Field-level
- Field `access.read` is boolean only ("does not support returning Query constraints"). When it returns false, "the entire property is omitted from the resulting document" ([field access](https://payloadcms.com/docs/access-control/fields)).
- In GraphQL, any field with `access.read` is generated as nullable, even when it is `required` (`withNullableType`: `const hasReadAccessControl = field.access && field.access.read` skips `GraphQLNonNull`; [source](https://github.com/payloadcms/payload/blob/main/packages/graphql/src/schema/withNullableType.ts)).

#### 3. Delivery credentials
- Payload has no separate delivery key. API keys belong to a user document in an auth collection with `useAPIKey`, and "access control" applies to them as to that user. The docs suggest a dedicated user per integration, with a role limited to what it needs. Changing the password does not revoke the key ([API keys](https://payloadcms.com/docs/authentication/api-keys)).
- Anonymous requests are the "public" reader: whatever `access.read` returns when `req.user` is absent.
- Unconfirmed: any guidance on API keys in browsers (the API keys page doesn't cover it).

#### 4. Visitors
- "Any Collection can opt-in to supporting Authentication". Use cases include "Customer accounts for an e-commerce app". Strategies are HTTP-only cookies, JWT and API keys ([auth overview](https://payloadcms.com/docs/authentication/overview)). Visitors are documents in an auth collection, and rules read `req.user` (roles are your own fields).

#### 5. Listings, references, search, feeds
- Listings: a Where constraint filters `find`. `findByID` on a document the constraint excludes returns NotFound (404). An access function returning `false` throws `Forbidden` (403) ([findByID source](https://github.com/payloadcms/payload/blob/main/packages/payload/src/collections/operations/findByID.ts), [executeAccess source](https://github.com/payloadcms/payload/blob/main/packages/payload/src/auth/executeAccess.ts)).
- References: when population can't load the related document, the raw ID stays. The source says `// ids are visible regardless of access controls`. Trashed documents become `null` ([relationshipPopulationPromise](https://github.com/payloadcms/payload/blob/main/packages/payload/src/fields/hooks/afterRead/relationshipPopulationPromise.ts)). Restricted documents therefore leak their IDs.
- Search plugin: drafts aren't synced by default (`syncDrafts: false`), and `skipSync` can exclude documents "based on user permissions or roles". The generated `search` collection's access is yours to override ([search plugin](https://payloadcms.com/docs/plugins/search)). Unconfirmed: its default read access.
- Webhooks/sitemaps: none built in. Payload offers hooks (code). Not applicable.

#### 6. Caching/CDN
- Unconfirmed: the REST and abuse docs don't mention Cache-Control, Vary or cache tags ([REST](https://payloadcms.com/docs/rest-api/overview), [preventing abuse](https://payloadcms.com/docs/production/preventing-abuse)). Caching is left to the app (e.g. Next.js).
- Files: Payload "ships with Access Control that runs _even on statically served files_". `disablePayloadAccessControl: true` rewrites URLs straight to the cloud host, which must then be public. S3 `signedDownloads` keeps "respecting your access control" ([storage adapters](https://payloadcms.com/docs/upload/storage-adapters)).

#### 7. GraphQL
- One schema, generated from the config. The GraphQL docs don't describe per-role schemas. There are `maxComplexity` and per-field `graphQL.complexity`, and playground and introspection are off in production by default ([GraphQL](https://payloadcms.com/docs/graphql/overview)). No persisted queries are documented. Access is enforced at resolve time, and fields with access become nullable (see 2).

#### 8. Pitfalls
- Local API: "local API operations override access control by default". Pass `user` and `overrideAccess: false` to enforce it ([Local API access](https://payloadcms.com/docs/local-api/access-control)). This is the classic leak in server-rendered front ends.
- Rules that depend on document data say little in the Access Operation, where `id`/`data`/`doc` are undefined ([overview](https://payloadcms.com/docs/access-control/overview)).
- Relationship IDs leak (see 5). `maxDepth` (default 10) limits population ([preventing abuse](https://payloadcms.com/docs/production/preventing-abuse), [depth](https://payloadcms.com/docs/queries/depth)).
- **Takeaway:** Rules are arbitrary code per collection, field and operation, with a Where query for item rules. Item visibility follows publishing only because the rule reads published fields. The trap is the Local API's skip-by-default.

### Directus

#### 1. Item-level
- Done with role and policy rules, not an editor flag. Since v11, "Policies are a group of permissions that can be applied to users or roles". Policies are additive, and item rules from several policies OR together ([access control](https://directus.com/docs/guides/auth/access-control)). Item permissions "use filter rules to define which items in a collection a user can access". The usual pattern is a Public read rule with `status = published` (and e.g. a `members_only` field editors set).
- Whether a flag change waits for publishing depends on your model. Directus filters the stored item, so a field change is instant. (Content versions hold unpublished edits; see 8.)
- The Public role is off by default, and collection read without a filter "exposes all items in that collection to anyone, including unauthenticated users and bots" ([access control](https://directus.com/docs/guides/auth/access-control)).
- Filters take dynamic variables: `$CURRENT_USER`, `$CURRENT_ROLE` (with related fields, e.g. `$CURRENT_USER.avatar.filesize`), `$NOW`, `$NOW(-1 year)` ([filter rules](https://directus.com/docs/guides/connect/filter-rules)).
- Policies carry IP allowlists, which remove the whole policy for other IPs, and 2FA ([access control](https://directus.com/docs/guides/auth/access-control)).

#### 2. Field-level
- Field permissions per collection and action: "a different set of fields can be provided to each action" ([access control](https://directus.com/docs/guides/auth/access-control)).
- Unpermitted fields are omitted ("Only fields you have permission to see will be returned"). When policies conflict, the field "will always be returned with the value `null` if not allowed in the given context", so clients "must treat `null` as both a value and an indication of restricted permissions" ([access control](https://directus.com/docs/guides/auth/access-control)).

#### 3. Delivery credentials
- No delivery keys. A static token is per user, doesn't expire, and "is stored in plain text in the `directus_users` collection". There are also expiring access/refresh tokens and an httpOnly session cookie ([tokens](https://directus.com/docs/guides/auth/tokens-cookies)). Scoping is the user's role and policies. Anonymous requests use the Public policy.
- Query-string tokens: "Tokens in the query string are stored in server logs, browser history, and intermediary proxy logs" ([best practices](https://directus.com/docs/guides/security/best-practices)).
- Unconfirmed: explicit guidance on static tokens in browsers.

#### 4. Visitors
- Visitors are `directus_users`: a user with no App/Admin access is "API-only" ([access control](https://directus.com/docs/guides/auth/access-control)).
- Self-registration is off by default. Registered users get the role set in project settings, with optional email verification and email filter rules ([creating users](https://directus.com/docs/guides/auth/creating-users)).
- SSO: `AUTH_<PROVIDER>_DEFAULT_ROLE_ID`, `ROLE_MAPPING` (groups to a role, first match), `GROUP_CLAIM_NAME` (default `groups`), `ALLOW_PUBLIC_REGISTRATION` ([SSO config](https://directus.com/docs/configuration/auth-sso)).
- Unconfirmed: using an external IdP's JWT directly as a Directus token.

#### 5. Listings, references, search, feeds
- Listings: item rules filter which items are returned ("define which items in a collection a user can access", [access control](https://directus.com/docs/guides/auth/access-control)). Unconfirmed: a doc statement that `?search` applies the same filter (expected, not verified).
- Single item: `readOne` throws `ForbiddenError` (403) when no permitted row matches, whether it is missing or forbidden ([items.ts](https://github.com/directus/directus/blob/main/api/src/services/items.ts)). Existence doesn't leak.
- Relations: Unconfirmed: the docs don't say whether a reference to an unreadable item is null, an ID or omitted.
- Flows (webhooks/automation): operations choose permissions: From Trigger, Public Role, Full Access or a role. The docs warn that with Full Access "any file ID in the flow data can be read" and advise "From Trigger or a specific role when file IDs come from user input" ([operations](https://directus.com/docs/guides/flows/operations)).
- Files: read on `directus_files` governs `/assets`. A token's user must be able to read the file, and cookies authenticate when present ([access files](https://directus.com/docs/guides/files/access)). "Never grant a public policy read access on `directus_files` without a filter" ([best practices](https://directus.com/docs/guides/security/best-practices)).

#### 6. Caching/CDN
- The data cache is off by default (`CACHE_ENABLED=false`). `CACHE_AUTO_PURGE` purges on writes, and `CACHE_CONTROL_S_MAXAGE` defaults to 0 ([cache config](https://directus.com/docs/configuration/cache)).
- The cache key hashes user, path, query (GraphQL query and variables), version, share and, with IP policies, the IP. It does not include the role ([get-cache-key.ts](https://github.com/directus/directus/blob/main/api/src/utils/get-cache-key.ts)).
- `Cache-Control` is `public` for requests without a role and `private` with one (when personalized). It is `no-cache` with auto-purge on global settings ([get-cache-headers.ts](https://github.com/directus/directus/blob/main/api/src/utils/get-cache-headers.ts)). No cache tags and no `Vary` are documented.
- Assets: `ASSETS_CACHE_TTL` (default 30d max-age). `ASSETS_CACHE_REVALIDATE` forces CDN revalidation ([files config](https://directus.com/docs/configuration/files)). Unconfirmed: public vs private on authenticated asset responses.

#### 7. GraphQL
- The schema is per caller: "two different users will have different schema, depending on their access permissions" (maintainer quote from a search snippet of [discussion #17546](https://github.com/directus/directus/discussions/17546), not fetched; the same point is confirmed by the fetched [RFC #21805](https://github.com/directus/directus/discussions/21805)).
- An RFC for one schema for all roles was declined. The maintainer argued a full schema would expose the data model to unauthenticated introspection, and pointed to the `/specs/graphql` endpoint for a per-role SDL ([RFC #21805](https://github.com/directus/directus/discussions/21805)).
- Unconfirmed: persisted or trusted queries. None found in the docs.

#### 8. Pitfalls
- Revisions and versions "return snapshots that can bypass current read permissions on the source collection". `directus_shares` exposes share tokens, and `directus_sessions` exposes session ids ([best practices](https://directus.com/docs/guides/security/best-practices)).
- "Treat every public permission as world-readable". Test public endpoints with unauthenticated requests ([best practices](https://directus.com/docs/guides/security/best-practices)).
- `null` is ambiguous between a value and "restricted" (see 2).
- **Takeaway:** Database-style row and column rules on roles and additive policies, with `$CURRENT_USER` variables. Visitors are real users, and the schema varies by role. Restriction is a filter on stored state, not a published property, and revisions/versions are side doors.

### Storyblok

#### 1. Item-level
- No per-story "restricted" flag for readers. Access is decided by which token reads. The public token reads "published content only". The preview token reads draft and published ([access tokens](https://www.storyblok.com/docs/concepts/access-tokens)).
- The Access Token Scopes app "narrows what a delivery access token can read, down to individual folders or content items", for protected areas where a signed-in visitor's token reaches only what they may see ([Access Token Scopes](https://www.storyblok.com/docs/apps/access-token-scopes)). It is an Elite-plan app ([app listing](https://www.storyblok.com/apps/token_permissions)). So the restriction is a folder or item scope on a token, set in settings and effective at once. It is not drafted with content.
- Restricted releases: a release can be restricted to users and roles. A Release token reads selected releases, and a request without sufficient access gets `403 Forbidden`. "If no token is selected for a restricted release, API access is public" ([Releases](https://www.storyblok.com/docs/apps/releases)). This covers unpublished content, not visitors.

#### 2. Field-level
- No field-level read restriction for delivery. `excluding_fields` is a client-chosen request parameter, not a control ([stories](https://www.storyblok.com/docs/api/content-delivery/v2/stories/retrieve-multiple-stories)). Not applicable otherwise.

#### 3. Delivery credentials
- Content Delivery API tokens are per space and read-only: Public ("Use this token in production frontends"), Preview, Asset (private assets), Release, and Theme (deprecated). Management personal tokens are separate, scoped, can expire, and must never be in front-end code ([access tokens](https://www.storyblok.com/docs/concepts/access-tokens)).
- The token goes "as a query parameter". The API supports CORS, so browsers call it directly ([CDN API intro](https://www.storyblok.com/docs/api/content-delivery/v2)). Public tokens are browser-safe by design.
- Scoping by folder or item needs the Access Token Scopes app (see 1). Unconfirmed: per-locale, per-content-type or per-field token scoping.

#### 4. Visitors
- No end-user or member system in the delivery API. The front end authenticates and picks a token, e.g. a scoped token per audience ([Access Token Scopes](https://www.storyblok.com/docs/apps/access-token-scopes)).
- Unconfirmed: the FAQ "Can you create password-protected entries" (it redirected to the access-tokens page when fetched). A search snippet said authentication "would need to be implemented in the frontend".

#### 5. Listings, references, search, feeds
- Unconfirmed: what a scoped token gets for an out-of-scope story (404 vs 401) and whether `resolve_relations` and `resolve_links` drop out-of-scope stories ([Access Token Scopes](https://www.storyblok.com/docs/apps/access-token-scopes) and the [stories endpoint](https://www.storyblok.com/docs/api/content-delivery/v2/stories/retrieve-multiple-stories) don't say).
- `search_term` matches name, slug, content and field values within whatever the token can read ([stories](https://www.storyblok.com/docs/api/content-delivery/v2/stories/retrieve-multiple-stories)).
- Webhooks carry ids only (`story_id`, `story_uuid`, `full_slug`, `action`), not content. Signing secrets are paid-plan only ([webhooks](https://www.storyblok.com/docs/concepts/webhooks)). Nothing restricted leaks besides the slug.
- Private assets: "only accessible via the Content Delivery API with an Asset type access token" and "resolve only through a signed URL". They are hidden from the library, and a 403 can also mean the asset is trashed ([assets](https://www.storyblok.com/docs/concepts/assets)). The signed URL comes from `cdn/assets/me` ([get signed URL](https://www.storyblok.com/docs/api/content-delivery/v2/assets/get-signed-url)). Temporary URLs "last for a week" by default, and the expiry is customizable ([gated content tutorial](https://www.storyblok.com/tp/how-to-serve-gated-content-with-storyblok-private-assets)).

#### 6. Caching/CDN
- CloudFront caches published delivery responses "for up to seven days". `cv` is a space-wide counter used as a cache key. Requests without `cv`, or with a stale one, are redirected (an uncached request). After a publish, `version` from the spaces endpoint becomes the new `cv`. A TTL on a public token freezes `cv` (`floor(version / ttl) * ttl`). Webhooks trigger app-side invalidation ([caching](https://www.storyblok.com/docs/concepts/caching), [v1 vs v2](https://www.storyblok.com/faq/cdn-v1-vs-v2-differences)).
- Restricted reads are separated by the token in the URL (the token is a query parameter, so it is part of the CDN key). No cache tags or `Vary`. GraphQL's CDN cache key includes the query and the `Token` and `Version` headers, for up to two minutes, draft included ([GraphQL](https://www.storyblok.com/docs/api/graphql)).
- Rate limits: 1000/s cached and 50/s uncached single stories ([CDN API intro](https://www.storyblok.com/docs/api/content-delivery/v2)). Per-visitor tokens or no `cv` would fall to uncached limits (inference).

#### 7. GraphQL
- Token in a `Token` header, plus a `Version` header. The schema is derived from component names (`PageItem`/`PageItems`). 100 req/s per token ([GraphQL](https://www.storyblok.com/docs/api/graphql)). Unconfirmed: per-token schemas, persisted queries and complexity limits (not documented).

#### 8. Pitfalls
- Preview tokens read drafts: keep them server-side ("keep the preview access token out of client-side bundles", per search snippet; Unconfirmed on a fetched page).
- A restricted release without a selected token is publicly readable ([Releases](https://www.storyblok.com/docs/apps/releases)).
- The official gated-asset tutorial uses a "fake" form submit, so the gate is only demo-grade ([tutorial](https://www.storyblok.com/tp/how-to-serve-gated-content-with-storyblok-private-assets)).
- Legacy unscoped personal access tokens are revoked on December 7, 2026 ([sunset notice](https://www.storyblok.com/mp/sunset-unscoped-personal-access-tokens), from search; not fetched: Unconfirmed).
- **Takeaway:** Restriction is per token, not per item. Public and preview tokens, plus a paid add-on that scopes tokens to folders or items. Members-only means the front end authenticates and chooses a token server-side. Private assets use signed, expiring URLs. CDN caching keys on `cv` and token.

## Read access to published content: Hygraph, DatoCMS, Prismic

Primary sources only, fetched 2026-12-13. "Unconfirmed:" marks claims no fetched primary source settled.

### Hygraph

#### 1. Item-level
- No "members-only" flag or system property on an entry. Restriction is a role rule: a content permission (on the public Content API or a Permanent Auth Token) can carry a **condition**, a JSON GraphQL `where` clause that limits the permission to matching entries, e.g. `{ "tags_contains_some": ["GraphQL", "SEO"] }` or `{ "author": { "id_in": [...] } }` ([permissions](https://hygraph.com/docs/api-reference/basics/permissions)).
- So an editor gates an entry by setting a field value that the public permission's condition excludes. The value is content, so it goes through draft/publish like any field. The permission rule itself is project configuration and applies at once. (The flag-field pattern is our inference; the docs only show tag and author conditions.)
- Condition limits: "Conditions cannot be applied to localized fields and do not support `search` capabilities", and "If a field is renamed or a referenced document ID changes, the condition becomes invalid" ([content permissions](https://hygraph.com/docs/getting-started/access-and-permissions/content-api-permissions)).
- Other scopes: per model ("Selecting multiple models at once is not supported, unless you select all models"), per locale, per stage, per environment ("Content permissions are environment-specific", up to 50 per environment). From/To stages restrict publish and unpublish only, not Read ([permissions](https://hygraph.com/docs/api-reference/basics/permissions)).

#### 2. Field-level
- Not available. The granular-permissions post says "Field level restrictions will be introduced in a future release" (published 2021-07-01, updated 2026-08-24) ([blog](https://hygraph.com/blog/introducing-granular-permissions)). The current permission docs scope only by model, locale, stage, environment and condition ([content permissions](https://hygraph.com/docs/getting-started/access-and-permissions/content-api-permissions)).
- The field "API Only" setting hides a field from the editing UI only. It is not a read restriction ([NextAuth tutorial](https://hygraph.com/blog/nextjs-authenticaton-with-nextauth-and-hygraph)).
- Workaround: put sensitive fields in a separate model with its own permission. A token scoped to `Post` "cannot access related models such as `Author`, `Asset`, or `SEO`" ([permissions](https://hygraph.com/docs/api-reference/basics/permissions)).

#### 3. Delivery API credentials
- Public (unauthenticated) Content API: "By default, all new projects disable public API access" ([authorization](https://hygraph.com/docs/api-reference/basics/authorization)). "Initialize defaults" grants Read on all models and locales for the default stage, PUBLISHED unless changed ([API access](https://hygraph.com/docs/getting-started/access-and-permissions/api-access)). The docs advise against mutation permissions on the public API ([API access](https://hygraph.com/docs/getting-started/access-and-permissions/api-access)).
- Permanent Auth Tokens (PATs) are Bearer JWTs. "A new token does not have any permissions enabled, by default". Each token has its own default stage and content permissions (model, locale, stage, condition), per environment. "Treat the token like a secret" ([API access](https://hygraph.com/docs/getting-started/access-and-permissions/api-access)).
- Browsers: when the front end mutates data, "you should hide this token at the server level, and not expose your PAT client-side" ([authorization](https://hygraph.com/docs/api-reference/basics/authorization)). Unconfirmed: any explicit guidance on read-only PATs in browsers.

#### 4. Visitor/end-user auth
- Hygraph has no visitor or member accounts. "Third-party authentication" is Auth0-based OAuth that attributes requests to a Hygraph *project user*, governed by that user's Hygraph roles, and it needs Support approval of the app. It is not a way to map site visitors ([authorization](https://hygraph.com/docs/api-reference/basics/authorization)).
- Hygraph's own auth tutorials put the identity provider (NextAuth, Auth0) in the front end's server and keep the PAT in server env vars ([NextAuth tutorial](https://hygraph.com/blog/nextjs-authenticaton-with-nextauth-and-hygraph), [Auth0 + Next.js](https://hygraph.com/blog/hasura-fit-setting-up-nextjs)). So the front end authenticates the visitor and picks a PAT.
- Unconfirmed: any feature that validates a third-party end-user JWT (JWKS, claims to roles) for Content API reads.

#### 5. Restricted items in listings, references, search, feeds
- Relations: a related model needs its own Read permission. Conditions on relations need Read on the related model ([content permissions](https://hygraph.com/docs/getting-started/access-and-permissions/content-api-permissions)).
- Webhooks: triggers filter by model, stage, action and source (PAT, member, Public API). Payloads can include all non-localized fields of the entry. The docs say nothing about applying read permissions to payloads ([webhooks](https://hygraph.com/docs/api-reference/basics/webhooks)). Sign them with a shared secret (`gcms-signature`).
- Unconfirmed: whether an entry outside a condition is silently omitted from lists, returned as `null` in a relation, or makes the query error. The docs don't say. Sitemaps: not a Hygraph feature.

#### 6. Caching/CDN
- Every Content API response is edge-cached ("Responses are cached across 190 Edge POPs"). The high-performance endpoint (Fastly Compute) invalidates by model + stage and by entry. "Mutation of content in the `DRAFT` stage won't invalidate content in the `PUBLISHED` stage". `stale-if-error` defaults to 24 h ([caching](https://hygraph.com/docs/api-reference/basics/caching)).
- Unconfirmed: how the cache key covers the `Authorization` token (whether PAT-scoped responses are kept apart from public ones). The caching page doesn't say.

#### 7. GraphQL
- Permissions filter data by model, locale, stage and condition. "GraphQL introspection is enabled by default, so anybody with access to your endpoint can traverse the graph" ([authorization](https://hygraph.com/docs/api-reference/basics/authorization)).
- Unconfirmed: per-token schema pruning, and any persisted or trusted query feature.

#### 8. Pitfalls
- "anybody with your API endpoint can query sensitive data, and perform destructive actions if configured incorrectly" ([authorization](https://hygraph.com/docs/api-reference/basics/authorization)).
- Conditions silently go invalid after a field rename or ID change, and can't use localized fields ([content permissions](https://hygraph.com/docs/getting-started/access-and-permissions/content-api-permissions)).
- Permissions are per environment, so a new environment starts without them ([permissions](https://hygraph.com/docs/api-reference/basics/permissions)).
- Webhook payloads carry field values whatever the read rules ([webhooks](https://hygraph.com/docs/api-reference/basics/webhooks)).
- **Takeaway:** item-level gating comes from role rules with a `where` condition on a PAT or the public API, so content (a flag field) can drive it. There are no field rules and no end users: the front end authenticates the visitor and picks a server-held PAT.

### DatoCMS

#### 1. Item-level
- No per-record visibility flag. A role's `read` permission can be scoped only by `environment`, `item_type` (model), `workflow` and `on_creator` (`anyone`/`self`/`role`), with no field-value condition ([role resource](https://www.datocms.com/docs/content-management-api/resources/role)). So gating works per model: put members-only content in its own model and leave it out of the public token's role.
- Rules: "everything which is not explicitly allowed is denied". Permissions are set per environment ([roles](https://www.datocms.com/docs/general-concepts/roles-and-permission-system)). Role changes are configuration and apply at once, not drafted with content.

#### 2. Field-level
- Not in the role model: there is no field attribute on item-type permissions ([role resource](https://www.datocms.com/docs/content-management-api/resources/role)). Per-locale scoping (`localization_scope`/`locale`) exists for create, update and publish but **not for `read`**, and needs Enterprise.
- What you get: with a model-restricted token, "any other field will be completely hidden from the GraphQL schema and response" ([CDA auth](https://www.datocms.com/docs/content-delivery-api/authentication)). This means fields that lead to models the role can't read.

#### 3. Delivery API credentials
- API tokens carry flags `can_access_cda`, `can_access_cda_preview` (drafts via `X-Include-Drafts: true`) and `can_access_cma`, plus a `role`. "The effective capabilities are the intersection of the Role and the API surface flags" ([access token](https://www.datocms.com/docs/content-management-api/resources/access-token)).
- New projects get read-only tokens ("CDA Only (Published)" and "CDA Only (Draft)") ([CDA auth](https://www.datocms.com/docs/content-delivery-api/authentication)). Since 2025-05-05 there is no default full-access token ([update](https://www.datocms.com/product-updates/we-no-longer-create-a-default-full-access-api-token-for-new-projects)).
- Environment: chosen per request (`X-Environment`, primary by default) ([endpoints](https://www.datocms.com/docs/content-delivery-api/api-endpoints)). Role permissions are scoped per environment, and the role's environment access (all, primary only, sandbox only) "takes precedence over the content-level permissions" ([roles](https://www.datocms.com/docs/general-concepts/roles-and-permission-system)).
- Browsers: DatoCMS treats the published read-only token as public: "you can safely expose the token to the frontend by placing it under `public`" ([Nuxt blog](https://www.datocms.com/blog/how-to-build-a-nuxt-blog)).

#### 4. Visitor/end-user auth
- No end users or members. Unconfirmed: any official DatoCMS guide on gated or members-only content. The implied pattern is a server-side token whose role can read the restricted model.

#### 5. Restricted items in listings, references, search, feeds
- With "Improved GraphQL Security" (default for projects since 2024-01-08, opt-in and irreversible for older ones), inaccessible fields are removed from the schema. Querying one is a validation error ("Field 'blackFridayOffer' doesn't exist on type 'Query'"). Before that change it returned `null` with no error and the schema revealed the model ([update](https://www.datocms.com/product-updates/improved-gql-visibility-control)).
- Unconfirmed: what a link field to a record the role can't read returns (it is likely removed with the model, but the docs don't say).
- Webhooks send the full CMA-serialized `entity`, plus `previous_entity` on update. You can filter by model or record and add basic auth and headers ([webhooks](https://www.datocms.com/docs/general-concepts/webhooks)). No read-permission filtering is documented.
- Assets: uploads get a public direct URL ([media area](https://www.datocms.com/docs/general-concepts/media-area)). Staff on the official forum: "Assets you upload to DatoCMS are publicly available" and "we still don't support authentication or rendering Asset URLs private" (2022) ([forum](https://community.datocms.com/t/how-to-secure-image-urls/3181)).

#### 6. Caching/CDN
- `X-Cache-Tags: true` returns tags in the `X-Cache-Tags` response header ([endpoints](https://www.datocms.com/docs/content-delivery-api/api-endpoints)). Attach them to pages and purge on the "CDA Cache Tags / invalidate" webhook ([cache tags](https://www.datocms.com/docs/content-delivery-api/cache-tags), [webhooks](https://www.datocms.com/docs/general-concepts/webhooks)).
- Unconfirmed: whether tags or CDN responses vary by token or role. The cache-tags page doesn't cover tokens, permissions or drafts.

#### 7. GraphQL
- The schema differs by token role: inaccessible models are pruned from schema and response ([update](https://www.datocms.com/product-updates/improved-gql-visibility-control)). This is a per-role schema in effect.
- Unconfirmed: any persisted or trusted query feature.

#### 8. Pitfalls
- Projects older than 2024-01-08 without the opt-in leak schema existence and answer `null` silently ([update](https://www.datocms.com/product-updates/improved-gql-visibility-control)).
- A token with `can_access_cda_preview` exposes drafts. Don't ship it to browsers ([access token](https://www.datocms.com/docs/content-management-api/resources/access-token)).
- Legacy full-access tokens: "ensuring it's used only in trusted environments" ([update](https://www.datocms.com/product-updates/we-no-longer-create-a-default-full-access-api-token-for-new-projects)).
- Assets stay public whatever the role ([forum](https://community.datocms.com/t/how-to-secure-image-urls/3181)).
- **Takeaway:** access is per role and per model, with the GraphQL schema pruned per token. There are no per-record or per-field read rules and no members. Restricted content means a separate model plus a server-held token, and assets are always public.

### Prismic

#### 1. Item-level
- None. Visibility is repository-wide: "All published content is publicly accessible through the API by default" ([fetch content](https://prismic.io/docs/access-token)), and the repository API reference describes no document-level restriction ([repository API](https://prismic.io/docs/repository-api-technical-reference)). Staff on the official forum: "If you want to have some sort of membership access, you would need to configure that in your web application" (2023) ([forum](https://community.prismic.io/t/does-api-access-level-also-apply-to-media-option-for-multiple-api-access-levels/14293)).

#### 2. Field-level
- None. Unconfirmed: no primary source mentions one; the only scoping documented is repository visibility and refs.

#### 3. Delivery API credentials
- Three repository visibility levels (published / release / archived) ([fetch content](https://prismic.io/docs/access-token)):
  - Open API: public / public / no access.
  - Public API for Master only (default): public / token required / no access.
  - Private API: token / token / no access.
- Release refs show up only with "a master+releases access token" or Open API ([repository API](https://prismic.io/docs/repository-api-technical-reference)).
- Browsers: "The access token is a secret. Do not use it in client-side requests" ([fetch content](https://prismic.io/docs/access-token)). In the client, `accessToken` is "Only needed if your repository is private" ([client v7](https://prismic.io/docs/technical-reference/prismicio-client/v7)).
- No scoping by locale, content type or field. Unconfirmed: per-environment tokens.

#### 4. Visitor/end-user auth
- No members. Prismic's own Next.js auth article gates the whole app with Clerk middleware, and Prismic plays no part in it (2024-04-04) ([blog](https://prismic.io/blog/nextjs-authentication)). Repository privacy "is binary" per a community member, and staff didn't contradict it ([forum](https://community.prismic.io/t/does-api-access-level-also-apply-to-media-option-for-multiple-api-access-levels/14293)).

#### 5. Restricted items in listings, references, search, feeds
- Nothing per document to omit. Webhooks carry only "A list of page IDs that changed" plus refs, with an optional `secret` field ([webhooks](https://prismic.io/docs/webhooks)), so no content leaks through them.
- Media stays public even in a private repo: "Any assets will still be public if someone has the URL to those assets" (staff, 2023) ([forum](https://community.prismic.io/t/does-api-access-level-also-apply-to-media-option-for-multiple-api-access-levels/14293)).

#### 6. Caching/CDN
- API on `your-repo-name.cdn.prismic.io`. Each publish makes a new master ref, and queries name a ref, so ref-addressed responses are versioned ([repository API](https://prismic.io/docs/repository-api-technical-reference)).
- The Next.js integration tags every call with one tag, `prismic`, caches "forever until the `prismic` tag is revalidated", and revalidates through a publish/unpublish webhook ([data cache](https://prismic.io/docs/nextjs/data-cache)).
- Unconfirmed: how the CDN treats tokened requests or `Vary`.

#### 7. GraphQL
- GraphQL is "deprecated ... not recommended for new projects" ([glossary](https://prismic.io/docs/glossary)). It is read-only, and the examples use GET ([GraphQL reference](https://prismic.io/docs/graphql-technical-reference)). `graphQLFetch` adds `prismic-ref` and `Authorization` headers ([client v7](https://prismic.io/docs/technical-reference/prismicio-client/v7)).
- No access-control role found. Unconfirmed: persisted queries, per-role schemas (neither is mentioned).

#### 8. Pitfalls
- A private repository doesn't make media private ([forum](https://community.prismic.io/t/does-api-access-level-also-apply-to-media-option-for-multiple-api-access-levels/14293)).
- Under Private API the token is needed for every read, so it must stay server-side ([fetch content](https://prismic.io/docs/access-token)).
- Staff advise doing membership in the web application ([forum](https://community.prismic.io/t/does-api-access-level-also-apply-to-media-option-for-multiple-api-access-levels/14293)). A second, private repository for gated content is our inference and is not documented.
- **Takeaway:** one switch per repository (published content public, or token-only) and nothing finer. Members-only content is entirely the front end's job (or a second repository), and media URLs are always public.

## Read restriction in headless CMSs: Umbraco, Optimizely CMS 12, Kontent.ai

Sources were fetched in December 2026. Umbraco source links point at `main` (v18 development) or `release-17.0.0`, as noted.

### Umbraco (Content Delivery API)

#### 1. Item-level
- Editors use **Public Access** (node menu, then "Public Access"). It restricts a page to specific members or to member groups, and asks for a login page and a "no access" page ([members tutorial](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/tutorials/members-registration-and-login)).
- Protection applies to descendants. `PublicAccessService.GetEntryForContent(path)` walks the node's path from the deepest id up and returns the first ancestor-or-self entry it finds ([source](https://github.com/umbraco/Umbraco-CMS/blob/main/src/Umbraco.Core/Services/PublicAccessService.cs)).
- It is **not versioned with content.** `PublicAccessEntry` rows are saved straight through `_publicAccessRepository.Save(entry)`, separately from document versions, with no publish step ([source](https://github.com/umbraco/Umbraco-CMS/blob/main/src/Umbraco.Core/Services/PublicAccessService.cs)).
  - Direct fetches see a change at once, because they check the cached entries per request.
  - Query results lag. The Delivery API index is updated by a queued background task that re-indexes every protected node on each change ([`DeliveryApiContentIndexHandlePublicAccessChanges`](https://github.com/umbraco/Umbraco-CMS/blob/release-17.0.0/src/Umbraco.Infrastructure/Examine/Deferred/DeliveryApiContentIndexHandlePublicAccessChanges.cs)), so the index is eventually consistent.
- Type-level hiding (not per item) uses `DisallowedContentTypeAliases` / `AllowedContentTypeAliases`, which are global settings ([Delivery API docs](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/content-delivery-api)).

#### 2. Field-level
- Nothing is built in. The documented extension points shape output, not access:
  - [`IDeliveryApiPropertyValueConverter`](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/content-delivery-api/custom-property-editors-support) for custom property output.
  - [`IApiContentResponseBuilder`](https://apidocs.umbraco.com/v17/csharp/api/Umbraco.Cms.Core.DeliveryApi.IApiContentResponseBuilder.html), which can be replaced.
- Unconfirmed: no official doc describes hiding a property per member group.

#### 3. Delivery API credentials
- `PublicAccess` decides whether the API is open or needs a key. `ApiKey` is that key, sent in the `Api-Key` header, and the same key unlocks `Preview: true` ([docs](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/content-delivery-api)).
- There is one key per installation, with no scoping by locale, type or field. The CVE below shows it acting as an org-wide key.
- Members are a separate layer: OAuth access tokens, covered under 4.

#### 4. Visitor auth
- Umbraco has built-in **members** and **member groups**.
- Member access is off by default: "By default, protected content is ignored by the Delivery API, and is never exposed through any API endpoints" ([protected content](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/content-delivery-api/protected-content-in-the-delivery-api)).
- Enabling `DeliveryApi:MemberAuthorization:AuthorizationCodeFlow` turns on an OpenIddict authorization server:
  - Flow: Authorization Code + PKCE, with `LoginRedirectUrls`.
  - Sign-in through built-in member login or an external identity provider.
  - Access tokens last 1 hour; refresh tokens come with `offline_access`.
  - Revoke, sign-out and userinfo endpoints exist; userinfo returns member groups in the role claim ([same page](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/content-delivery-api/protected-content-in-the-delivery-api)).
- For server-to-server, `ClientCredentialsFlow.AssociatedMembers` maps a client id and secret to an "API Member" ([server-to-server](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/content-delivery-api/protected-content-in-the-delivery-api/server-to-server-access)).
- Mapping in code: the token's member key and role claims become `ProtectedAccess`, which is checked against the Public Access rules ([`RequestMemberAccessService`](https://github.com/umbraco/Umbraco-CMS/blob/main/src/Umbraco.Cms.Api.Delivery/Services/RequestMemberAccessService.cs)).

#### 5. Restricted items elsewhere
- **Direct item endpoints:** 401 when not logged in, 403 when logged in without access ([`ContentApiItemControllerBase.HandleMemberAccessAsync`](https://github.com/umbraco/Umbraco-CMS/blob/main/src/Umbraco.Cms.Api.Delivery/Controllers/Content/ContentApiItemControllerBase.cs)).
  - by-ids returns an error if *any* requested item is denied, rather than filtering it out.
- **Query, children and descendants:** denied items are omitted.
  - The index query adds `protected:n OR protectedAccess:(u:{member} r:{group}…)` ([selector builder, v17](https://github.com/umbraco/Umbraco-CMS/blob/release-17.0.0/src/Umbraco.Cms.Api.Delivery/Services/QueryBuilders/ApiContentQuerySelectorBuilder.cs)).
  - With member auth off, protected nodes are never indexed at all ([value set builder](https://github.com/umbraco/Umbraco-CMS/blob/release-17.0.0/src/Umbraco.Infrastructure/Examine/DeliveryApiContentIndexValueSetBuilder.cs)).
  - `total` reflects only the visible items.
- **References (pickers):** the reference is kept, with name, route and id, but its properties are cleared when expanded. The code comment says the link is kept so it can "return 401 and cause a redirect to a login screen" ([`ElementOnlyOutputExpansionStrategy`](https://github.com/umbraco/Umbraco-CMS/blob/main/src/Umbraco.Cms.Api.Common/Rendering/ElementOnlyOutputExpansionStrategy.cs)).
  - Before 13.15.1, 17.5.3 and 18.0.2, expansion leaked full properties (see 8).
- **Webhooks:** they are separate from Public Access.
  - The "Legacy" payload (the default before v18) "may include data that should not be exposed". "Minimal" sends ids only and "Extended" sends everything relevant ([webhooks](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/webhooks)).
  - Unconfirmed: whether webhook payloads are filtered for protected nodes. Nothing documents that.
- **Sitemaps:** not part of the Delivery API (no endpoint documented).

#### 6. Caching / CDN
- Built-in output caching is off by default and defaults to 10 s when on ([output caching](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/content-delivery-api/output-caching)).
  - It varies on `Accept-Language`, `Accept-Segment` and `Start-Item`.
  - Responses are tagged with the item key, ancestor keys and content type, and evicted on publish, unpublish, move and delete, and when a referenced item is saved.
- The code is explicit that access is decided *after* the cache answers and that "the cache key doesn't reflect that decision" ([`DeliveryApiOutputCachePolicyBase`](https://github.com/umbraco/Umbraco-CMS/blob/main/src/Umbraco.Cms.Api.Delivery/Caching/DeliveryApiOutputCachePolicyBase.cs)). So the cache is skipped when:
  - the caller has no public access (an API key-only setup);
  - basic auth is on;
  - the request carries any credentials: an `Authorization` header or a valid member token.
- A response that contains a protected item is never stored (`CanStore` ⇒ `!IsProtected`) ([content policy](https://github.com/umbraco/Umbraco-CMS/blob/main/src/Umbraco.Cms.Api.Delivery/Caching/DeliveryApiOutputCacheContentPolicy.cs)).
- Unconfirmed: what `Cache-Control` or `Vary` headers are sent to an external CDN for member responses.

#### 7. GraphQL
- Not applicable: Umbraco CMS documents only a REST Delivery API ([docs](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/content-delivery-api)).

#### 8. Pitfalls
- **CVE-2026-69197 / GHSA-wr57-hqmp-fgvh** (High, 8.7): Public Access was checked only on the requested node ([OSV](https://osv.dev/vulnerability/CVE-2026-69197), [GitHub advisory](https://github.com/umbraco/Umbraco-CMS/security/advisories/GHSA-wr57-hqmp-fgvh)).
  - Protected nodes reached through Content Picker or MNTP (including pickers nested in blocks and RTE) leaked their name, route and id, and with `?expand` all their properties.
  - It also bypassed the allowed/disallowed content-type settings.
  - Direct fetches still returned 401.
  - Fixed in 13.15.1, 17.5.3 and 18.0.2.
- The docs warn against public OIDC clients for web apps. Discarded tokens stay valid until they expire unless revoked. Redirect URLs must be exact, with no wildcards ([protected content](https://docs.umbraco.com/umbraco-cms/develop-with-umbraco/headless-and-apis/content-delivery-api/protected-content-in-the-delivery-api)).
- With external identity providers, members' two-factor authentication is not available through the API (same page).

**Takeaway**
- Restriction is an ACL on the tree (member or group per node, inherited), stored outside content versions, so it is instant and not drafted.
- Each read path needs its own check: direct gives 401/403, listings omit, references become a link stub, the cache skips credentialed requests. The one path that was missed (reference expansion) became a High CVE.

### Optimizely CMS 12 (Content Delivery API v3, Optimizely Graph)

#### 1. Item-level
- Every content item has an ACL: users and groups with Read, Create, Change, Delete, Publish and Administer. A typical item gives "Everyone" Read ([access rights](https://docs.optimizely.com/cms-12/docs/access-rights-without-opti-id)).
- "Content inherits access rights from its closest parent item by default". Removing Everyone means "you must login to access content, even if it is published" (same page).
- The CDA exposes "content that has read access for the 'Everyone' role … by default" ([quick start](https://docs.optimizely.com/cms-12/api/quick-start)).
- Unconfirmed: whether ACL changes are versioned or drafted. The docs don't say. They appear to be set in admin/edit as instant settings, not as content properties.

#### 2. Field-level
- No per-role field ACL is documented. Developers strip properties in code:
  - `IContentFilter` before conversion; it can use `HttpContext`, so it can be per request.
  - `IContentApiModelFilter` after conversion ([customize data](https://docs.optimizely.com/cms-12/api/how-to-customize-data-returned-to-clients)).
- Graph: the `Include` allowlist (`ContentIds`, `ContentTypes`) keeps "content with sensitive data" from being synced at all. `OutputOnly` only turns off search and filter on a property ([Graph install](https://docs.optimizely.com/cms-12/docs/install-and-configure-optimizely-graph-on-your-site)).
- Unconfirmed: a per-role field filter in Graph.

#### 3. Delivery credentials
- **CDA** has no API keys; access is by identity.
  - `DisableScopeValidation = true` makes the CDA accept anonymous requests ([API auth](https://docs.optimizely.com/cms-12/api/api-authentication)).
  - `AllowedScopes` requires one of the listed scopes, and `RequiredRole` requires a role to have Read on each item ([configuration](https://docs.optimizely.com/cms-12/api/configuration)).
  - v3 made `MinimumRoles` and the old `RequiredRole` obsolete in favour of `ContentDeliveryApiOptions.RequiredRole` / `AllowedScopes` ([breaking changes v3](https://docs.optimizely.com/cms-12/api/breaking-changes-version-3)).
- **Graph** has keys:
  - A **single key** is "public access", read-only for published content that the Everyone group can read ([auth](https://docs.optimizely.com/graph/docs/authentication), [single key](https://docs.optimizely.com/graph/docs/single-key)). Graph advises: "Never expose secrets or tokens in front-end code unless you use a single key for public content." It also says single keys should still be rotated and treated as sensitive.
  - **HMAC (app key + secret)** gives admin access (see 4).
  - **Basic** auth "offers limited security" and is for trusted environments ([basic](https://docs.optimizely.com/graph/docs/basic)).
  - Unconfirmed: whether Graph keys can be scoped by locale or type.

#### 4. Visitor auth
- The CMS has its own users and roles. The CDA reads secured content with "OpenID Connect and Bearer Tokens (JWT)" through `EPiServer.OpenIDConnect`, with authorization code, client credentials and password grants ([API auth](https://docs.optimizely.com/cms-12/api/api-authentication), [configuration](https://docs.optimizely.com/cms-12/api/configuration)). The token's roles are evaluated against the item ACL.
  - Unconfirmed in the official docs: the exact evaluation rule. A forum answer, not primary, says role claims are checked against the ACL.
- **Graph** uses the front end's identity, which it trusts:
  - HMAC "is equivalent to querying as a super user", returning all content regardless of publication status or RBAC ([HMAC](https://docs.optimizely.com/graph/docs/hmac)).
  - Adding both `cg-username` and `cg-roles` filters results to items whose RBAC list includes `u:{USER}:Read` or `r:{ROLE}:Read`.
  - Roles are comma-split and then percent-decoded, so a comma in a role name must be sent as `%2C`.
  - The server, holding the secret, asserts who the visitor is.

#### 5. Restricted items elsewhere
- Graph queries filter restricted items out per the RBAC headers. Single-key queries return only Everyone-readable content ([HMAC](https://docs.optimizely.com/graph/docs/hmac), [single key](https://docs.optimizely.com/graph/docs/single-key)).
- Graph webhooks carry ids only: `journalId`, `docId` ([Graph webhooks](https://docs.optimizely.com/graph/docs/webhooks)).
- Unconfirmed in the docs: the CDA's status code (401, 403 or 404) for a denied item, and whether `/children` silently omits denied children.

#### 6. Caching / CDN
- The CDA sets `Cache-Control` from `HttpResponseExpireTime` ([quick start](https://docs.optimizely.com/cms-12/api/quick-start)).
  - Unconfirmed: whether it varies or marks authenticated responses private.
- The DXP guidance says ETags are fine only when the API does "not serve dynamic content or include personalization" ([DXP delivery assurance](https://docs.optimizely.com/dxp/docs/delivery-assurance-concepts)).
- The Graph caching guide lists "Authentication-dependent content" under "Never cache", and says to use `private` ("only browser cache, not CDN") for user-specific content ([caching best practices](https://docs.optimizely.com/graph/docs/caching-best-practices)).
  - Unconfirmed in the official docs: that Graph's CDN caches only single-key requests. A certification page, not the docs, claims this.

#### 7. GraphQL
- Graph's **cached templates** (`stored=true`, `cg-stored-query: template`) are for latency only. They do not restrict which queries may run; unsupported variable types fall back to "cached queries" ([cached templates](https://docs.optimizely.com/graph/docs/cached-templates)).
- Access control is the key type plus the `cg-username`/`cg-roles` headers.
- The schema is per site, not per role. With `OnlySyncContentTypesInWhitelistToSchema`, the `Include` types define it ([install](https://docs.optimizely.com/cms-12/docs/install-and-configure-optimizely-graph-on-your-site)).

#### 8. Pitfalls
- "You should not expose content that contains secure information, such as API keys" through the CDA ([quick start](https://docs.optimizely.com/cms-12/api/quick-start)).
- HMAC without the RBAC headers returns drafts and restricted content: any server path that forgets the headers leaks everything ([HMAC](https://docs.optimizely.com/graph/docs/hmac)).
- A malformed `%` in those headers is "passed through unchanged" rather than rejected (same page).
- Graph's `Include` allowlist is the way to keep sensitive content out of the index entirely ([install](https://docs.optimizely.com/cms-12/docs/install-and-configure-optimizely-graph-on-your-site)).

**Takeaway**
- The same per-item ACL (Everyone, roles, users; inherited) governs both APIs.
- The CDA checks the caller's own OIDC identity. Graph indexes the ACL and trusts a back end holding the HMAC secret to assert user and roles per query, while a public single key sees only Everyone-readable published content.

### Kontent.ai

#### 1. Item-level
- None for delivery. Published items are public unless the whole environment uses secure access: "Without secure access, your assets and published content items are publicly available by default" ([secure access](https://kontent.ai/learn/docs/security/secure-access/typescript)).
- Roles and collections govern only who sees and edits content in the app. Roles can differ "in each collection and language" ([roles](https://kontent.ai/learn/docs/users-roles/roles)). The collections page describes no effect on public delivery ([collections](https://kontent.ai/learn/docs/collections)).
- Unconfirmed: any item-level visibility flag. None is documented.

#### 2. Field-level
- None documented. Unconfirmed: any per-element delivery restriction.

#### 3. Delivery credentials
- Secure access is switched on **per environment**. Then "Delivery API requires an API key with each API request for content", for both REST and GraphQL ([secure access](https://kontent.ai/learn/docs/security/secure-access/typescript)).
- Delivery keys carry permissions:
  - **Secure access:** published content.
  - **Content preview:** latest and unpublished content.
- Keys "can be limited to specific environments". That is the only documented scope: there is no collection, type, language or field scoping ([API keys](https://kontent.ai/learn/docs/apis/api-keys), [Delivery API keys](https://kontent.ai/learn/docs/apis/delivery-api/api-keys)).
- Keys expire (1 year by default, from 1 minute to 5 years), and regenerating one revokes the old key after a few minutes (same pages).
- **Not for browsers:** "Retrieve content on the server side and NOT on the client side to prevent leaking your API keys" ([secure access](https://kontent.ai/learn/docs/security/secure-access/typescript)).
- **Secure assets** are a separate key, enabled through support per environment for Delivery and/or Preview; "Fetch assets on the server side" ([secure access, .NET](https://kontent.ai/learn/docs/security/secure-access/net)).

#### 4. Visitor auth
- Kontent.ai has no end users or members. Its docs cite "content hidden behind sign-in walls" as a reason for secure access but give no member model ([secure access](https://kontent.ai/learn/docs/security/secure-access/typescript)).
- So the front end authenticates visitors and filters content itself. The Delivery API can filter on `system.collection`, `system.workflow_step` and taxonomy (`elements.x[contains]=…`) ([filtering](https://kontent.ai/learn/docs/apis/delivery-api/filtering-parameters)).
- Unconfirmed: any official guidance that recommends collections or taxonomies for member-only content.

#### 5. Restricted items elsewhere
- Not applicable per item: secure access is all or nothing per environment.
- Webhooks carry metadata only, including collection, type and language; to get the content, "use the metadata … to retrieve the updated object" ([webhooks](https://kontent.ai/learn/docs/webhooks/webhooks/net)).
  - They can be filtered by collections, content types and languages, and target either published or preview, not both.
  - They are signed with `X-Kontent-ai-Signature` (HMAC-SHA-256).

#### 6. Caching / CDN
- The Delivery API sits behind a CDN (Fastly) that "stores responses to every successful API request". Changed content is purged, along with other cached responses that contain it ([caching](https://kontent.ai/learn/docs/apis/delivery-api/how-the-api-caches-your-content)).
- Unconfirmed: whether the CDN cache is keyed by API key for secure access. The docs don't say.

#### 7. GraphQL
- The Delivery GraphQL API uses the same secure access and preview keys. Limits are complexity 2000 and depth 124; responses are CDN-cached, and cached responses aren't rate-limited ([GraphQL](https://kontent.ai/learn/docs/apis/delivery-graphql-api)).
- No persisted or trusted queries and no per-role schema are documented.

#### 8. Pitfalls
- Never ship the Delivery key to browsers ([secure access](https://kontent.ai/learn/docs/security/secure-access/typescript)).
- Turning secure access off doesn't revoke keys; they work again if it is turned back on ([Delivery API keys](https://kontent.ai/learn/docs/apis/delivery-api/api-keys)).
- Secured assets need their own key and server-side fetching ([secure access, .NET](https://kontent.ai/learn/docs/security/secure-access/net)).

**Takeaway**
- Read restriction is environment-wide only: one secret key turns the whole Delivery API private.
- There are no members, item ACLs or field rules. Gating per visitor is entirely the front end's job: a server-side proxy holding the key, filtering by collection or taxonomy it chooses.

## Read access to published content: Drupal, WordPress, Craft CMS

Primary sources only (official docs, API references, source on GitHub/drupalcode). Items not confirmed in a primary source are marked "Unconfirmed:". Sources were fetched in December 2026 (Drupal 11.x source, WordPress trunk, WPGraphQL `main`, Craft 5.x docs and source).

### Drupal (JSON:API, node access, field permissions)

#### 1. Item-level
- In core, item-level read restriction means entity access. JSON:API "does not bypass any of the existing security measures and it does not add any layer of its own". It respects entity access, field access and the `internal` flag ([JSON:API security considerations](https://www.drupal.org/docs/core-modules-and-themes/core-modules/jsonapi-module/security-considerations)).
- Nodes use the grants system. `hook_node_access_records` stores, per node, which realm and grant ID it requires (the `{node_access}` table). `hook_node_grants` says which grant IDs a user holds per realm and operation. If no access module is enabled, core writes a node-ID-0 "view all" record for realm `all` ([hook_node_grants](https://api.drupal.org/api/drupal/core%21modules%21node%21node.api.php/function/hook_node_grants/11.x)).
- The grants system does not distinguish published from unpublished nodes: "It is the module's responsibility to provide appropriate realms to limit access to unpublished content" ([hook_node_grants](https://api.drupal.org/api/drupal/core%21modules%21node%21node.api.php/function/hook_node_grants/11.x)).
- Order of checks: the `bypass node access` permission comes first. Then `hook_ENTITY_TYPE_access` implementations can allow, forbid or ignore. "If all modules ignore the access request, then the node_access table is used" ([node access topic](https://api.drupal.org/api/drupal/core%21modules%21node%21node.module/group/node_access/10)).
- Editor-facing options come from contrib modules:
  - Content Access sets view access per content type by role and, optionally, per node by role, through node grants ([Content Access](https://www.drupal.org/project/content_access)).
  - Group gives "basic members who can only view content within the Group" ([Group](https://www.drupal.org/project/group)).
- Drafted or instant: Unconfirmed in a primary source whether per-node grants from Content Access or Group are revisioned with the content. They live in `{node_access}` records, not on revisions, which suggests they take effect immediately. Published status is a field on the entity.
- Revisions: JSON:API checks `view all revisions` (and content moderation's latest-version check) for non-default revisions ([EntityAccessChecker.php](https://git.drupalcode.org/project/drupal/-/raw/11.x/core/modules/jsonapi/src/Access/EntityAccessChecker.php)).

#### 2. Field-level
- Core has `hook_entity_field_access($operation, $field_definition, $account, $items)`, which returns an `AccessResultInterface` and is invoked from `EntityAccessControlHandler::fieldAccess()` ([hook_entity_field_access](https://api.drupal.org/api/drupal/core%21lib%21Drupal%21Core%21Entity%21entity.api.php/function/hook_entity_field_access/11.x)).
- JSON:API calls `$field->access('view', …)` per field. When access is denied it returns a `CacheableOmission`, so the field is left out of the response and the access result's cacheability is kept ([ResourceObjectNormalizer.php](https://git.drupalcode.org/project/drupal/-/raw/11.x/core/modules/jsonapi/src/Normalizer/ResourceObjectNormalizer.php)).
- Filtering checks field access before any field item exists, through `hook_jsonapi_entity_field_filter_access`. "Clients should only be able to filter by data that they can view" ([jsonapi.api.php](https://git.drupalcode.org/project/drupal/-/raw/11.x/core/modules/jsonapi/jsonapi.api.php)).
- The contrib Field Permissions module adds "View own value" and "View anyone's value" per field and role. Once enabled on a field, access is denied by default. It works on any entity type ([Field Permissions](https://www.drupal.org/project/field_permissions)).
- Fields can also be disabled per resource type. Disabled fields are dropped (`isFieldEnabled`, [ResourceObject.php](https://git.drupalcode.org/project/drupal/-/raw/11.x/core/modules/jsonapi/src/JsonApiResource/ResourceObject.php)), and the security docs recommend disabling unused resources and fields ([security considerations](https://www.drupal.org/docs/core-modules-and-themes/core-modules/jsonapi-module/security-considerations)).

#### 3. Delivery credentials
- Core has no delivery API keys. A request runs as anonymous or as an authenticated Drupal user, and that user's permissions and grants apply. "No authentication is required if anonymous users can access content entities" ([Fetching resources](https://www.drupal.org/docs/core-modules-and-themes/core-modules/jsonapi-module/fetching-resources-get)).
- Simple OAuth (contrib) issues OAuth2/OIDC tokens where "a scope grants a permission or a role" ([Simple OAuth](https://www.drupal.org/project/simple_oauth)).
- Scoping by environment, locale or content type is not a key concept. Scoping is done through permissions and roles.

#### 4. Visitors
- Drupal has real end users with roles. With Simple OAuth, a front end gets per-user tokens whose scopes map to roles or permissions ([Simple OAuth](https://www.drupal.org/project/simple_oauth)).
- Node grants map users to access by realm and grant ID, so custom rules can map any user attribute to grants ([hook_node_grants](https://api.drupal.org/api/drupal/core%21modules%21node%21node.api.php/function/hook_node_grants/11.x)).

#### 5. Listings, references, search, feeds
- Single resource the user cannot view:
  - Returns a 403 with "The current user is not allowed to GET the selected resource."
  - If `view label` access is allowed (default revisions only), it returns a label-only resource object instead ([EntityAccessChecker.php](https://git.drupalcode.org/project/drupal/-/raw/11.x/core/modules/jsonapi/src/Access/EntityAccessChecker.php)).
- Collections, to-many related responses and `included` drop inaccessible items. They add `meta.omitted`, which "contains helpful information and links about why the response may not contain all the expected resource". JSON:API responses "never contain resources that the user is not permitted to view" ([change record 2994489](https://www.drupal.org/node/2994489)). This replaced per-item `meta.errors` ([issue 2995522](https://www.drupal.org/node/2995522)).
- Count mismatch: Unconfirmed in drupal.org docs. Acquia's docs (not Drupal's) say `meta.count` can exceed `data.length` ([Acquia response document](https://dev.acquia.com/source-cms/reference/response-document/)).
- Collection queries cannot call `$entity->access()` before the SQL runs. JSON:API instead uses filter-access subsets (`AMONG_ALL`, `AMONG_PUBLISHED`, `AMONG_ENABLED`, `AMONG_OWN`) plus `hook_query_TAG_alter` for finer rules ([jsonapi.api.php](https://git.drupalcode.org/project/drupal/-/raw/11.x/core/modules/jsonapi/jsonapi.api.php)).
- Listings elsewhere must use an entity query, which adds the `node_access` tag. The tag "does not check the published/unpublished status of nodes" ([node access topic](https://api.drupal.org/api/drupal/core%21modules%21node%21node.module/group/node_access/10)).
- Relationships (references):
  - `ResourceIdentifier::toResourceIdentifiers()` builds identifiers (UUID and bundle) for referenced entities with no entity access check. It skips only internal resource types ([ResourceIdentifier.php](https://git.drupalcode.org/project/drupal/-/raw/11.x/core/modules/jsonapi/src/JsonApiResource/ResourceIdentifier.php)).
  - So relationship `data` can name an entity the reader cannot fetch. It is filtered only by field access on the referencing field.
  - Dangling references become a `missing` identifier. Untested here; this is from reading the source.
- Search: Search API does not restrict access unless a processor is enabled. "Content access" adds node-access checks at query time, and "Entity status" excludes unpublished items from the index. Both warn that recently unpublished content leaks until re-indexed unless "Index items immediately" is on ([Search API processors](https://www.drupal.org/docs/8/modules/search-api/getting-started/processors)).
- Sitemaps and webhooks: Unconfirmed. Core has no webhook or change feed, and sitemap behaviour depends on contrib, so it was not verified.

#### 6. Caching
- Access results carry cacheability, which JSON:API adds to every resource and field ([EntityAccessChecker.php](https://git.drupalcode.org/project/drupal/-/raw/11.x/core/modules/jsonapi/src/Access/EntityAccessChecker.php), [ResourceObjectNormalizer.php](https://git.drupalcode.org/project/drupal/-/raw/11.x/core/modules/jsonapi/src/Normalizer/ResourceObjectNormalizer.php)).
- Cache contexts include `user.permissions`, `user.roles` and `user.node_grants:%operation`. The last has max-age 0 by default, so it cannot be optimized away ([cache contexts](https://www.drupal.org/docs/drupal-apis/cache-api/cache-contexts)).
- The Internal Page Cache serves anonymous users only and "assumes pages are identical for all anonymous users". It ignores cookies and other headers, so cache contexts are not applied there. Dynamic Page Cache covers authenticated users ([Internal Page Cache](https://www.drupal.org/docs/administering-a-drupal-site/internal-page-cache), [cache contexts](https://www.drupal.org/docs/drupal-apis/cache-api/cache-contexts)).
- Core has a regression test that `meta.omitted` does not leak cache metadata ([testLeakCacheMetadataInOmitted](https://api.drupal.org/api/drupal/core%21modules%21jsonapi%21tests%21src%21Functional%21JsonApiRegressionTest.php/function/JsonApiRegressionTest%3A%3AtestLeakCacheMetadataInOmitted/9)).

#### 7. GraphQL
- Not applicable: core ships JSON:API, not GraphQL. The contrib GraphQL module was not covered.

#### 8. Pitfalls
- "Don't make the mistake of confusing filters for access control … Always perform access checks on the backend." The `status` filter is a performance tip only ([filtering](https://www.drupal.org/docs/core-modules-and-themes/core-modules/jsonapi-module/filtering)).
- JSON:API exposes every non-internal entity type by default. The docs recommend:
  - auditing entity and field access;
  - disabling unused resources and fields;
  - read-only mode, which mitigates "hypothetical, as-yet-unknown bugs";
  - a permission gate on all routes ([security considerations](https://www.drupal.org/docs/core-modules-and-themes/core-modules/jsonapi-module/security-considerations)).
- Read-only mode allows GET only; writes get a 405 ([change record 3039960](https://www.drupal.org/node/3039960)).
- Advisories:
  - SA-CORE-2021-010: JSON:API "does not properly restrict access to certain content" ([SA-CORE-2021-010](https://www.drupal.org/sa-core-2021-010)).
  - SA-CONTRIB-2018-081: insufficient access checks on filtered collection GETs, fixed with the new filter-access hooks ([SA-CONTRIB-2018-081](https://www.drupal.org/sa-contrib-2018-081)).
- Grants are cached per user; Search API can serve results by stale grants (above).
- **Takeaway:** Drupal never adds its own API keys. Every read is a user's entity and field access, enforced per item and per field. Collections drop items and explain why in `meta.omitted`, but relationship identifiers are not access-filtered. Cacheability (`user.node_grants`, `user.permissions`) travels with every access result.

### WordPress (REST API, WPGraphQL, private and password-protected posts)

#### 1. Item-level
- Per post or page, an editor picks one of three visibility options ([Content visibility](https://wordpress.org/documentation/article/content-visibility/)):
  - **Public:** the default.
  - **Private:** "Privately Published", visible only "to those with the appropriate permission levels (Editor or Administrator)".
  - **Password protected:** "The title … is shown, along with a password prompt."
- Visibility is a post status (`private`) or a field (`post_password`), not a folder or role rule.
- Only Super Admin, Administrator and Editor hold `read_private_posts` and `read_private_pages`. Subscribers do not ([Roles and capabilities](https://wordpress.org/documentation/article/roles-and-capabilities/)).
- Members-only access by role needs plugins or custom capabilities. Restricting a whole site is "not part of the core WordPress product" ([Content visibility](https://wordpress.org/documentation/article/content-visibility/)).
- Drafted or instant: Unconfirmed. Status and password are columns on the post row and change when the post is saved or updated. Nothing found says they are staged with a revision.

#### 2. Field-level
- REST controls fields through `context` (`view`, `embed`, `edit`). For example, a user's `email` exists only in `edit` ([Users reference](https://developer.wordpress.org/rest-api/reference/users/)), and `edit` needs edit capabilities (`rest_forbidden_context`, [posts controller](https://raw.githubusercontent.com/WordPress/wordpress-develop/trunk/src/wp-includes/rest-api/endpoints/class-wp-rest-posts-controller.php)).
- Core REST has no per-field read permission by role for custom fields.
- WPGraphQL's Model layer makes "restricted" objects expose only an allow-list of fields: `id`, `databaseId`, `slug`, `uri`, `link`, `status`, `hasPassword`, `isRestricted`, `titleRendered` and similar. Other fields return null. The allow-list is filterable (`graphql_allowed_fields_on_restricted_type`) ([Model/Post.php](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/src/Model/Post.php), [Model/Model.php](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/src/Model/Model.php)).
- In WPGraphQL, "Output fields you are not allowed to read continue to resolve to `null`." The schema is the same for every user ([WPGraphQL auth docs](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/docs/authentication-and-authorization.md)).

#### 3. Delivery credentials
- There are no delivery keys. Reads are anonymous, or authenticated as a WordPress user by cookie with nonce, or by Application Passwords over HTTP Basic auth ([Application passwords guide](https://make.wordpress.org/core/2020/11/05/application-passwords-integration-guide/)).
- Application Passwords authenticate as the user with that user's capabilities. Per-application scoping was only a future plan, and they are enabled by default only over HTTPS ([Application passwords guide](https://make.wordpress.org/core/2020/11/05/application-passwords-integration-guide/)).
- WPGraphQL recommends Application Passwords or JWT for headless, mobile and server-to-server use ([WPGraphQL auth docs](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/docs/authentication-and-authorization.md)).
- None of these credentials is meant for browsers. Unconfirmed: no explicit statement was found.

#### 4. Visitors
- WordPress has real users with roles, so a front end authenticates the visitor as a WordPress user.
- Password-protected posts use a per-post shared password, not identity. REST takes it as `?password=` on single-item requests ([Posts reference](https://developer.wordpress.org/rest-api/reference/posts/)). The server compares it with `hash_equals` and answers a wrong password with 403 `rest_post_incorrect_password` ([posts controller](https://raw.githubusercontent.com/WordPress/wordpress-develop/trunk/src/wp-includes/rest-api/endpoints/class-wp-rest-posts-controller.php)).
- Since WPGraphQL 2.5.4, requests carrying only a cookie (no nonce) are "treated as logged out" ([Smart Cache persisted queries](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql-smart-cache/docs/persisted-queries.md)). Missing or falsy nonces are "downgraded to guest" ([WPGraphQL auth docs](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/docs/authentication-and-authorization.md)).

#### 5. Listings, references, search, feeds
- REST, single private post (all from the [posts controller](https://raw.githubusercontent.com/WordPress/wordpress-develop/trunk/src/wp-includes/rest-api/endpoints/class-wp-rest-posts-controller.php) and [server](https://raw.githubusercontent.com/WordPress/wordpress-develop/trunk/src/wp-includes/rest-api/class-wp-rest-server.php)):
  - `check_read_permission` allows `publish` or `current_user_can('read_post')`.
  - Otherwise the server returns `rest_forbidden` with `rest_authorization_required_code()`, which is 401 when logged out and 403 when logged in.
  - A nonexistent ID gives 404 `rest_post_invalid_id`.
  - So the status code distinguishes "exists but private" from "missing". This is my reading of the source.
- REST listings:
  - The `status` filter defaults to `publish`. Asking for `private` without `read_private_posts` (or another status without `edit_posts`) gives `rest_forbidden_status` (401/403).
  - Each item in a collection is also checked with `check_read_permission`, and unreadable items are skipped (`continue`).
  - Password-protected posts do appear, with `content.protected: true`, the title shown and `content.rendered` and `excerpt.rendered` set to `''` ([posts controller](https://raw.githubusercontent.com/WordPress/wordpress-develop/trunk/src/wp-includes/rest-api/endpoints/class-wp-rest-posts-controller.php)).
- WPGraphQL ([Model/Post.php](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/src/Model/Post.php), [Model/Model.php](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/src/Model/Model.php)):
  - Private-status posts without `read_private_posts` are "private", and their model is not built.
  - Password-protected posts are "restricted" for anyone lacking `edit_others_posts`: only allow-listed fields are returned, `password` and content are not, and `hasPassword` is true.
  - Attachments inherit their parent's privacy.
- In WPGraphQL connections, public user queries remove users who are not published authors ([WPGraphQL concepts](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/docs/wpgraphql-concepts.md)). Unconfirmed: whether private posts are dropped from a connection or returned as null nodes.
- Filters a caller may not use are narrowed or match nothing, "never ignored". The decision "does not reveal whether matching data exists" ([WPGraphQL auth docs](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/docs/authentication-and-authorization.md)).
- Sitemaps: core sitemaps query `post_status => 'publish'` with no password exclusion. From source, password-protected posts therefore appear in sitemaps and private ones do not ([class-wp-sitemaps-posts.php](https://raw.githubusercontent.com/WordPress/wordpress-develop/trunk/src/wp-includes/sitemaps/providers/class-wp-sitemaps-posts.php)).
- Webhooks: Unconfirmed; core has no webhooks.
- In WPGraphQL Smart Cache, a draft creating or a user with no published content triggers no purge. Visibility changes (public to not public, and back) do purge ([cache invalidation](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql-smart-cache/docs/cache-invalidation.md)).

#### 6. Caching
- REST sends no-cache headers when `is_user_logged_in()`, through the filter `rest_send_nocache_headers` ([server](https://raw.githubusercontent.com/WordPress/wordpress-develop/trunk/src/wp-includes/rest-api/class-wp-rest-server.php)). Unconfirmed: any `Vary` handling.
- WPGraphQL Smart Cache works like this ([network cache](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql-smart-cache/docs/network-cache.md)):
  - Public data is cached at the host's edge via GET requests.
  - Responses are tagged with the `x-graphql-keys` header (Varnish xkey, Fastly surrogate keys) and purged by tag on WordPress events.
  - The default lifetime is 10 minutes.
  - Its docs say to use GET "when querying public data".

#### 7. GraphQL
- WPGraphQL has one schema for everyone, never varied by user ([WPGraphQL auth docs](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql/docs/authentication-and-authorization.md)).
- Persisted queries (Smart Cache) are documents stored as a `graphql_document` post type. Each has allow/deny rules and its own max-age ([persisted queries](https://raw.githubusercontent.com/wp-graphql/wp-graphql/main/plugins/wp-graphql-smart-cache/docs/persisted-queries.md)).
  - The "Allow only specific queries" mode locks the endpoint to allowed documents. Since 2.3.3 this applies to every request except `manage_options` users. Before that, authenticated callers bypassed the allow list.
  - So allow-listing restricts which query shapes run. It does not decide which data a user may see; the Model layer still does that.
- Public introspection is off by default. A depth limit is available. Cost-based complexity limiting "is not implemented" ([WPGraphQL security](https://www.wpgraphql.com/docs/security)).

#### 8. Pitfalls
- "Anything that is publicly exposed by WordPress is publicly exposed by WPGraphQL" ([WPGraphQL security](https://www.wpgraphql.com/docs/security)).
- Editors and administrators see private and protected posts without the password and can make them public ([Content visibility](https://wordpress.org/documentation/article/content-visibility/)).
- Known leaks:
  - 4.7.1 fixed REST exposing post authors' data via `/wp/v2/users` (CVE-2017-5487) ([4.7.1 release](https://wordpress.org/news/2017/01/wordpress-4-7-1-security-and-maintenance-release/)).
  - The REST plugin's beta 10 fixed "attachments uploaded to private posts are publicly queryable" ([WP REST API beta 10](https://make.wordpress.org/core/2016/01/11/wp-rest-api-version-2-0-beta-10-with-security-releases/)).
  - 7.1.5 fixed "Unauthenticated information disclosure exposing private taxonomy terms via the REST API search endpoint" and email disclosure via the REST comments endpoint ([7.1.5 release](https://wordpress.org/news/2026/11/wordpress-7-1-5-release/)).
- Unconfirmed: any advisory about excerpts of password-protected posts leaking through REST. Current code blanks the rendered excerpt.
- **Takeaway:** WordPress has two item-level levers, the `private` status (capability-based) and a shared per-post password. REST hides private items (401/403 versus 404, which reveals existence) and returns password posts as stubs. WPGraphQL's Model layer returns restricted objects with an allow-list of fields and nulls the rest. Persisted queries are allow-listing for caching and shape, not data access.

### Craft CMS (GraphQL schemas and tokens)

#### 1. Item-level
- Front-end visibility is the element status. An element is enabled or disabled, globally and per site. For entries, Post Date and Expiry Date give Pending, Live and Expired, and "Live … is the default status used in entry queries" ([elements](https://craftcms.com/docs/5.x/system/elements.html), [entries](https://craftcms.com/docs/5.x/reference/element-types/entries.html)).
- No core flag marks an entry members-only for front-end readers.
- The `viewEntries:[SectionUID]` permission governs viewing entries per section; it is a user permission ([user management](https://craftcms.com/docs/5.x/system/user-management.html)). Unconfirmed: whether it affects front-end Twig queries. For GraphQL user tokens, see 4.
- Twig templates gate pages with `{% requireLogin %}` (redirect to login) and `{% requirePermission 'x' %}`, which gives 403 if the user lacks the permission directly or through a group ([Twig tags](https://craftcms.com/docs/5.x/reference/twig/tags.html)).
- Drafted or instant: status changes are saved with the element. Craft's drafts can stage a disabled state ("disabling an element in a provisional draft"; [elements](https://craftcms.com/docs/5.x/system/elements.html)).

#### 2. Field-level
- Schema tokens: Unconfirmed in docs; the source shows no field-level restriction. Schemas scope element sources (sections, entry types, volumes and so on), not fields ([GraphQL docs](https://craftcms.com/docs/5.x/development/graphql.html)).
- User-authenticated GraphQL (5.12+) respects field layout user conditions. Custom fields hidden from the user are left out of the generated types. Fields whose visibility varies by element resolve to `null` ([Generator.php](https://raw.githubusercontent.com/craftcms/cms/5.x/src/gql/base/Generator.php), [helpers/Gql.php](https://raw.githubusercontent.com/craftcms/cms/5.x/src/helpers/Gql.php)).

#### 3. Delivery credentials (all from the [GraphQL docs](https://craftcms.com/docs/5.x/development/graphql.html) unless noted)
- There is one **public schema**, disabled by default, used when no token is sent.
- **Private schemas** are reached with `Authorization: Bearer {token}`.
  - Tokens are 32-character random strings, created by admins only. "Multiple tokens may be created for each schema."
  - Tokens are stored in the database per environment; schemas are in project config.
  - To revoke, regenerate the token.
- Schemas scope reading and mutating per section or entry type, nested entry field, volume, global set, category or tag group and user group. They also scope sites (`getAllowedSites`) and optional "inactive elements", drafts and revisions components ([helpers/Gql.php](https://raw.githubusercontent.com/craftcms/cms/5.x/src/helpers/Gql.php)).
- Read-only configuration queries are available since 5.12.
- A schema can be query-only (no mutate permissions). "Carefully protect tokens for schemas that allow mutations!"
- Craft sets `access-control-allow-origin: *` by default and suggests restricting it with a CORS filter.
- Browser use: Unconfirmed. There is no explicit guidance on whether read-only tokens may ship to browsers.

#### 4. Visitors
- Craft has real users and groups. Craft Pro supports public registration with a default group, and groups' permissions are additive ([user management](https://craftcms.com/docs/5.x/system/user-management.html)).
- Since 5.12, GraphQL accepts per-user OAuth access tokens and personal access tokens (scopes `graphql:read` and `graphql:write`; expiry 7, 30 or 90 days, or one year) ([GraphQL docs](https://craftcms.com/docs/5.x/development/graphql.html)).
  - Craft builds the schema for that user: "entries in a section are only queryable if the user can view entries in it".
  - "Drafts, revisions, and disabled elements are only available to users with control panel access."
  - Categories, tags and global sets are unavailable to these requests.
  - The resolver adds `->editable()` for user-authenticated entry queries ([resolvers/elements/Entry.php](https://raw.githubusercontent.com/craftcms/cms/5.x/src/gql/resolvers/elements/Entry.php)).
- Without user tokens, the front end picks a schema token itself. The mapping from visitor to token is the front end's job. Unconfirmed: no doc describes visitor-to-schema mapping.

#### 5. Listings, references, search, feeds
- Out-of-scope sections return nothing. If the schema allows no sections, the entries query returns an empty collection ([resolvers/elements/Entry.php](https://raw.githubusercontent.com/craftcms/cms/5.x/src/gql/resolvers/elements/Entry.php)).
- The `status`/`archived` arguments exist only if the schema can query inactive elements, and `drafts`/`draftOf` only if it can query drafts ([ElementArguments.php](https://raw.githubusercontent.com/craftcms/cms/5.x/src/gql/base/ElementArguments.php)). Otherwise queries use the default `live` status.
- Relations and references to disabled elements: Unconfirmed in docs. They presumably follow the default `live` status of element queries.
- Search, sitemaps and webhooks: Unconfirmed. Core has no sitemap or webhook feature that was verified here.

#### 6. Caching
- `enableGraphqlCaching` is on by default and caches "per access token". The cache is invalidated when an element is saved, the structure changes or a schema is saved ([general config](https://craftcms.com/docs/5.x/reference/config/general.html)).
- Batched queries are cached and invalidated as a whole ([GraphQL docs](https://craftcms.com/docs/5.x/development/graphql.html)).
- User-authenticated results are cached "separately for each user, and vary by their current permissions" ([GraphQL docs](https://craftcms.com/docs/5.x/development/graphql.html)).
- Pitfall: a pending entry going live, or a live one expiring, emits no event ("Craft can't emit status-change events"), so time-based visibility does not trigger invalidation by itself. `staticStatuses` plus a cron of `update-statuses` is the documented alternative ([entries](https://craftcms.com/docs/5.x/reference/element-types/entries.html)).
- CDN and `Vary`: Unconfirmed; no documented CDN or surrogate-key integration was found.

#### 7. GraphQL
- Craft effectively has a schema per token: the SDL differs by what the token's schema allows (arguments like `status` and `drafts` appear only when allowed; [ElementArguments.php](https://raw.githubusercontent.com/craftcms/cms/5.x/src/gql/base/ElementArguments.php)).
- Persisted, allowed or trusted queries: Unconfirmed. None were found in the docs; the GraphQL page search found no such feature.
- Limits are `maxGraphqlComplexity`, `maxGraphqlDepth`, `maxGraphqlResults` and `maxGraphqlBatchSize`. All default to 0, meaning unlimited. `enableGraphqlIntrospection` defaults to true ([general config](https://craftcms.com/docs/5.x/reference/config/general.html)).

#### 8. Pitfalls
- Tokens for mutating schemas "are effectively as dangerous as a user with the equivalent permissions" ([GraphQL docs](https://craftcms.com/docs/5.x/development/graphql.html)).
- CORS is wide open by default ([GraphQL docs](https://craftcms.com/docs/5.x/development/graphql.html)).
- Limits are off by default, and introspection is on by default ([general config](https://craftcms.com/docs/5.x/reference/config/general.html)).
- Time-based statuses do not invalidate caches (see 6).
- **Takeaway:** Craft's read control is coarse. A token maps to a schema, which scopes element sources and sites and decides whether inactive or draft content is even queryable. There is no field-level control for tokens. Per-user permission and field-condition filtering exists only for user-authenticated GraphQL (5.12+), with caching per token or per user.

