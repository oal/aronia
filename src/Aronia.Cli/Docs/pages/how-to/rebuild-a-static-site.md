# Rebuild a static site when content is published

Connect an event webhook on changeset.published to your build trigger, so a static site rebuilds after content changes.

> **At a glance**
>
> Your static site reads published content from the Query API (using a read token if it includes restricted pages), and your HTTPS build endpoint triggers a rebuild when notified.
>
> - Subscribe to `changeset.published` for changesets and schedules, and for plans, migrations, and sync when they publish, and add `entry.published`, `entry.unpublished`, and `entry.deleted` if editors publish directly from the shared draft ([Create the webhook](/docs/how-to/rebuild-a-static-site#create-the-webhook)).
> - Verify the `webhook-id`, `webhook-timestamp`, and `webhook-signature` headers, deduplicate by `webhook-id`, and return `2xx` within the default 10-second timeout once the build is queued ([Start a build from the delivery](/docs/how-to/rebuild-a-static-site#start-a-build-from-the-delivery)).
> - To avoid full rebuilds, save the `next` cursor from `/api/query/v1/feed` and apply only `upsert` and `remove` items, falling back to a full build on `badCursor` ([Build from the change feed](/docs/how-to/rebuild-a-static-site#build-from-the-change-feed)).
> - Test the path without publishing using `dotnet aronia webhooks test <id>`, and inspect failures with `dotnet aronia webhooks deliveries <id>` ([Check it worked](/docs/how-to/rebuild-a-static-site#check-it-worked)).

A static front end renders published content at build time, so it needs a new build after content changes. Connect an Aronia event webhook to your build trigger so the host posts a signed request to your endpoint whenever a changeset publishes, and your endpoint starts a build.

The site must read published content from the [Query API](/docs/ref/query-api), such as an Astro site using the [content layer loader](/docs/ref/js) or a custom static generator. You also need an HTTPS build trigger endpoint, such as a CI job, deploy hook, or build server.

## Create the webhook

Subscribe an `events` webhook to `changeset.published`. Publishing a changeset emits `changeset.published`, including scheduled publishes. Plan runs and [content migrations](/docs/how-to/content-migrations) emit it only when they publish the changeset (`publish: true`). Environment sync emits it only for a sync finish that publishes.

```sh
dotnet aronia webhooks create static-rebuild \
  --url https://builds.example.com/hooks/aronia \
  --event changeset.published \
  --header "Authorization: Bearer $BUILD_HOOK_TOKEN"
```

`--header` is optional and repeatable. Passing `--header` replaces any existing headers on the webhook. Use `--no-headers` with `webhooks update` to clear them. The command prints the signing secret (`whsec_...`) once. Store it on your build service to verify deliveries (see [Webhook deliveries](/docs/ref/webhook-deliveries)). You can also manage webhooks in the admin or in configuration (see [Webhooks](/docs/topics/webhooks)).

Publishing a single entry directly from the shared draft emits `entry.published` instead of `changeset.published`. Unpublishing or deleting directly from the shared draft emits `entry.unpublished` or `entry.deleted`. When those actions happen inside a changeset, Aronia records `changeset.changeAdded` and emits `entry.*` only when the changeset publishes. If editors publish directly from the shared draft, add `--event entry.published`, `--event entry.unpublished`, and `--event entry.deleted`, and trigger a build for those events too.

> **Tip: Subscribing to both kinds double-fires**
>
> A changeset publish emits both the per-entry `entry.*` events and then `changeset.published`, as separate deliveries with different `webhook-id`s, so subscribing to both double-fires for one publish. Coalesce by `changesetId` or accept duplicate builds.

## Start a build from the delivery

Handle the webhook in your build service:

1. Verify the `webhook-id`, `webhook-timestamp`, and `webhook-signature` headers with the webhook's secret, and reject requests whose signature does not match. Use `verifyWebhook` from `@aronia-cms/client` in JavaScript, or see the [webhook deliveries reference](/docs/ref/webhook-deliveries) for JavaScript and C# examples.
2. Trigger a build for the events you subscribed to. Ignore `webhook.test` messages if your receiver should not rebuild for tests, or accept them to test the path without publishing.
3. Return `2xx` as soon as you record or queue the build so the receiver responds before the default 10-second timeout. Deliveries are at-least-once and retry on failure, so use `webhook-id` to ignore duplicate triggers you already queued.

`changeset.published` deliveries carry the changed entries at `data.payload.entries`, and event deliveries carry `data.cacheTags` except `webhook.test`. A full rebuild can ignore them. A cache purge or partial rebuild can use `data.cacheTags`. The [Events and webhook payloads](/docs/ref/events) reference lists every payload field. For incremental builds, see [Build from the change feed](/docs/how-to/rebuild-a-static-site#build-from-the-change-feed).

## Build from published content

A full build reads every route and resolves each page. The `routes` endpoint is paged and returns 50 routes per page by default, or up to 500 with `limit`. Page through it with `limit` and `cursor` until `next` is null:

```http
GET /api/query/v1/sites/main/routes?locale=en&limit=500
GET /api/query/v1/sites/main/resolve?path=/about&locale=en
```

Read as an anonymous visitor for public content, or pass a read token if the static site includes restricted pages. The [Query API reference](/docs/ref/query-api) covers listings, trees, selection, and auth.

> **Note: The Astro loader builds public pages only**
>
> The [content layer loader](/docs/ref/js) reads as a signed-out visitor regardless of the client's token and leaves restricted pages out. A site with restricted pages needs a custom build path that reads with a token and a visitor. See [Headless front ends](/docs/topics/headless).

### Build from the change feed

To avoid rebuilding every page on each publish, keep a cursor and apply only changes:

1. On the first build, request the change feed with `since=latest` (`GET /api/query/v1/feed?site=main&since=latest`). It returns `{ "items": [], "next": "<cursor>", "more": false }`. Save `next`, then read every paged route and resolve each page.
2. On later builds, read the feed from the saved cursor. Feed items carry only `kind`, `id`, `type`, `locale`, and `at`, with no path. For each `upsert`, look up the entry by ID to get its current URL before resolving it. Keep an ID-to-path map from the full build so you know which file a `remove` deletes. Save the new `next` cursor and follow `more` until it is `false`. If the host rejects the cursor with `badCursor` (for example, after a reset or a [move to another database server](/docs/how-to/backups)), run a full build.
3. Pass a read token to include restricted pages. The feed applies the same visibility rules as other Query API reads.

[Render a site with Astro](/docs/how-to/astro-front-end#static-builds) explains static builds with the content layer loader, and the [Query API change feed](/docs/ref/query-api) lists the fields and cursor rules.

## Check it worked

1. Publish a changeset and confirm that the build starts.
2. Run `dotnet aronia webhooks deliveries <id>` to inspect recent deliveries, response statuses, and failures. Run `dotnet aronia webhooks test <id>` to send a signed `webhook.test` delivery without publishing.
3. If a delivery fails, check that the host can reach the URL, that it uses `https` outside development, and that the receiver responds within `Aronia:Webhooks:Timeout` (10 seconds by default). The [webhook deliveries reference](/docs/ref/webhook-deliveries) covers retries and automatic disabling after repeated failures.

Source: https://getaronia.com/docs/how-to/rebuild-a-static-site
