# Webhook deliveries

Payload format, HTTP headers, HMAC-SHA256 signatures, retry backoff, and endpoint options for webhooks.

> **At a glance**
>
> Each webhook delivery is an HTTP `POST` with a Standard Webhooks JSON body signed with HMAC-SHA256.
>
> - `events` webhooks send one delivery per matching event, while `revalidate` webhooks send batched cache tags and ignore `Events`, `Sites`, `Types`, and `Locales` ([Webhook deliveries](/docs/ref/webhook-deliveries#webhook-deliveries)).
> - Pass `--include document` to send one delivery per event and locale with the entry payload, shaped and filtered by `--select` and `--where` ([Documents in deliveries](/docs/ref/webhook-deliveries#documents-in-deliveries)).
> - Verify the [signature](/docs/ref/webhook-deliveries#signatures) against the raw request body before parsing JSON, and reject timestamps more than five minutes off. The signing secret is printed once when the webhook is created.
> - Deliveries are [at least once and may arrive out of order](/docs/ref/webhook-deliveries#retries-and-backoff). Deduplicate with `webhook-id`, return `2xx` within `Aronia:Webhooks:Timeout` (10 seconds by default), and note that endpoints are disabled after 20 consecutive failures over 24 hours.
> - Outside `development`, URLs must use `https` and cannot target loopback or private addresses without `AllowPrivateTargets` ([Endpoint options](/docs/ref/webhook-deliveries#endpoint-options)).

A delivery is an HTTP `POST` from Aronia to a webhook's endpoint. For steps to create an endpoint and verify deliveries, see [Receive a webhook](/docs/how-to/receive-webhooks). For concepts and when to use webhooks, see [Webhooks](/docs/topics/webhooks). For event types and payloads, see [Events and webhook payloads](/docs/ref/events).

## Webhook deliveries

A delivery is a `POST` with a JSON body in the [Standard Webhooks](https://www.standardwebhooks.com/) format (`{ "type", "timestamp", "data" }`). A webhook is one of two kinds, `events` or `revalidate`.

### Events webhooks

Each matching event is one delivery, with message ID `msg_{event id without hyphens}`:

```json
{
  "type": "entry.published",
  "timestamp": "2027-03-01T09:00:00Z",
  "data": {
    "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90",
    "type": "entry.published",
    "at": "2027-03-01T09:00:00Z",
    "entryId": "0195f3a1-0c2b-7a10-9d4e-1f2a3b4c5d6e",
    "changesetId": "0195f3a2-4a0b-7c1d-8e2f-3a4b5c6d7e8f",
    "actor": { "kind": "user", "id": "ada@example.com", "client": null },
    "payload": {
      "type": "article",
      "site": "main",
      "parts": [ { "locale": "en", "version": "0195f3a2-5b1c-7d2e-8f3a-000000000001", "number": 3, "changedFields": ["heading"] } ],
      "locales": ["en"],
      "routes": [ { "site": "main", "locale": "en", "path": "/news/hello" } ],
      "moved": []
    },
    "cacheTags": ["e:0195f3a1-0c2b-7a10-9d4e-1f2a3b4c5d6e", "l:main:article:en", "x:main"],
    "visibility": []
  }
}
```

`timestamp` is the event's time. `data` holds the event record and, for entry events, `visibility`. `visibility` is the entry's effective visibility when the event was dispatched. It is a list of requirements that must all hold, where each requirement is a list of names any one of which admits a reader. It is `[]` for public entries, or `null` when the entry no longer exists. A receiver building a public index can drop any event whose `visibility` is not `[]`.

### Documents in deliveries

A webhook with `include: document` gets one delivery per event and locale, with message ID `msg_{event id}_{locale}` (using the event ID without hyphens). Its `data` object adds these fields:

| Field | Value |
| --- | --- |
| `locale` | The locale of this delivery. Events that name locales are sent for those locales (subject to the webhook's `Locales` filter). Events that name none are sent for every locale of the entry's site. |
| `document` | `{ "source": "published" | "draft", "layer", "version", "locale", "body" }`, or `null`. `layer` is `shared` or the changeset's ID for a draft, and `null` for a published document. `body` is the document in Query API format, shaped by the webhook's `select`. |
| `documentReason` | Set when an entry event omits its document. Values are `documentGone` (no document exists in that source and locale), `documentWithheld` (the webhook's reader cannot read it), or `documentTooLarge` (`body` exceeds 1,000,000 JSON characters or expanded items exceed `Aronia:Query:MaxExpandedSize`). Narrow `select` to reduce size. |

> **Note: Documents are read as the webhook's last editor**
>
> The document is read when the event is dispatched using the permissions of the user who last created or updated the webhook, so fields they cannot see are omitted. Re-enabling a webhook alone does not change its reader.

Webhooks declared in configuration read as the system. When `where` is set, events whose document does not match are not delivered. Events without a document to check (such as unpublishes and deletes) are delivered with IDs only, so receivers can remove stale records.

A `where` filter that the Query API would refuse (such as comparing a number to a text field) is rejected when creating or updating a webhook, and prevents the host from starting when set in configuration. If an existing stored webhook has a `where` filter that is now rejected, it delivers its events with IDs only and the webhook shows the warning (`documentWarning`, via `webhooks.get`).

With `visibility: public`, deliveries include only what an anonymous reader can read. Drafts are never included, and fields with a visibility restriction are omitted from `body`. An event about an entry the public cannot read is sent with `payload: null`, empty `cacheTags`, no document, and `documentReason: documentWithheld`.

### Revalidate webhooks

A revalidate webhook receives every event that includes cache tags (direct publishes, changeset publishes, schema changes, and content resets), except the individual entry events of a changeset publish. It ignores `Events`, `Sites`, `Types`, and `Locales` filters. Its type is always `aronia.revalidate`:

```json
{
  "type": "aronia.revalidate",
  "timestamp": "2027-03-01T09:00:00Z",
  "data": {
    "tags": ["e:0195f3a1-0c2b-7a10-9d4e-1f2a3b4c5d6e", "l:main:article:en", "r:main:en", "x:main"],
    "event": { "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "type": "changeset.published", "at": "2027-03-01T09:00:00Z" },
    "part": 1,
    "parts": 1
  }
}
```

An event with more tags than `Aronia:Webhooks:MaxTagsPerDelivery` (default `250`) splits into multiple deliveries numbered by `part` of `parts`. Message IDs take the form `msg_{event id}_{part}` (using the event ID without hyphens). Single-part deliveries omit `_{part}`.

Every publish that can change a site's published content emits `x:{site}` for each affected site, including the entry's site, every site of the model when a shared entry or referrer changes, and each site named by a moved anchor or route tag. Schema changes and `content.reset` emit `x:{site}` for every site they can change. A response whose tags exceeded `Aronia:Cache:MaxTags` carries `s:{site}` and `x:{site}`, so the receiver purges it through `x:{site}`. In the delivered tags, `s:{site}` means the whole site.

For headless front ends, `createRevalidateHandler` from `@aronia-cms/client` (mounted at `/__aronia/revalidate`) verifies these deliveries and purges the tags. The `@aronia-cms/astro` and `@aronia-cms/tanstack-start` adapters expose `/__aronia/revalidate` to purge only the affected pages when a revalidate secret is configured (`ARONIA_REVALIDATE_SECRET` or `revalidateSecret`). Without one, the route answers `404`. See [Headless front ends](/docs/topics/headless).

### Test messages

`dotnet aronia webhooks test <id>` sends `{ "type": "webhook.test", "timestamp", "data": { "webhook", "name" } }` to either kind of webhook, signed the same way.

## Headers

| Header | Value |
| --- | --- |
| `Content-Type` | `application/json; charset=utf-8` |
| `User-Agent` | `Aronia-Webhooks/1.0` |
| `webhook-id` | Message ID. Remains identical across retries and redeliveries so receivers can deduplicate. |
| `webhook-timestamp` | Attempt timestamp in Unix seconds. |
| `webhook-signature` | `v1,` followed by the base64 signature. Receivers should accept any matching signature in a space-separated list. |

Custom `Headers` on a webhook (such as a receiver API key) are sent on every request. Set them through `webhooks.create` or `webhooks.update`, or pass repeatable `--header "Name: value"` options in the CLI (each value is split at the first colon and trimmed). Passing headers replaces the existing set. Pass `--no-headers` with `webhooks update` to clear them.

Custom headers are bound to the target origin. If you change the URL's scheme, host, or port, pass the headers again or clear them, or the update is refused.

Header names must be 1 to 64 letters, digits, and hyphens, and cannot start with `webhook-` or equal `Content-Type`. Content-header names that a request cannot carry as custom headers are also refused: `Allow`, `Content-Disposition`, `Content-Encoding`, `Content-Language`, `Content-Length`, `Content-Location`, `Content-MD5`, `Content-Range`, `Expires`, and `Last-Modified`. Header values must be single-line printable ASCII (tabs are allowed). Values with a line break, another control character, or a non-ASCII character fail with `badInput`.

Aronia never prints header values, though values passed on the command line remain in your shell history. Webhooks declared in configuration cannot set custom headers.

## Signatures

Aronia signs every delivery following the [Standard Webhooks](https://www.standardwebhooks.com/) specification, so existing Standard Webhooks libraries verify deliveries out of the box.

The signature is an HMAC-SHA256 digest over `{webhook-id}.{webhook-timestamp}.{body}`. Its key is the decoded base64 bytes after the `whsec_` prefix. In the `webhook-signature` header, the value is `v1,` followed by the base64 digest. Receivers should accept any matching signature in the space-separated list.

The `webhook-id` header is the message ID. It stays the same across retries and redeliveries so a receiver can deduplicate. The `webhook-timestamp` header is the attempt's time in Unix seconds. The signing secret is printed once when a webhook is created.

> **Warning: Verify the raw body and the timestamp before parsing**
>
> Verify the signature against the raw request body before parsing JSON, and reject any `webhook-timestamp` more than five minutes from the current time to prevent replay attacks.

Any Standard Webhooks library handles both checks. For JavaScript and C# examples of verifying a delivery, see [Verify the signature](/docs/how-to/receive-webhooks#verify-the-signature).

A project that references Aronia can call `Aronia.Webhooks.WebhookSignature.Verify(secret, id, timestamp, signatures, body, now, tolerance)` instead.

## Retries and backoff

Any `2xx` response counts as a success. Any other status code, or no response within `Aronia:Webhooks:Timeout` (default 10 seconds), counts as a failed attempt. Only the response status decides success or failure. A response body that does not finish within the timeout does not fail the attempt. Redirects are not followed. The host stores the first 2 KB of each response with the delivery (`dotnet aronia webhooks deliveries <id>`).

After a failed attempt, the retry delay starts at 30 seconds and doubles with each attempt (60, 120, 240 seconds, up to 6 hours) with ±10% jitter. Once attempts reach `Aronia:Webhooks:MaxAttempts` (default 8), the delivery is marked dead. Calling `webhooks.redeliver` (`dotnet aronia op webhooks.redeliver`) resends any delivery, including a dead one, using the same message ID. If consecutive failures reach `Aronia:Webhooks:FailureThreshold` (default 20) over at least `Aronia:Webhooks:FailurePeriod` (default 24 hours), the webhook is disabled.

If the receiver or a proxy closes a keep-alive connection as a delivery is sent and no response bytes arrive, the host immediately resends the message once on a new connection. The resend keeps the same `webhook-id` with a new signature. Both sends count as one attempt and share its timeout.

> **Warning: Delivery is at least once and out of order**
>
> Delivery is at least once, and messages can arrive out of order while an earlier delivery is retrying. Use `webhook-id` to deduplicate and the event's `at` timestamp to order them.

## Endpoint options

Webhooks are created through `webhooks.create` (`dotnet aronia webhooks create` or **System**, **Webhooks** in the admin) or declared in configuration under `Aronia:Webhooks:Endpoints:{name}`. Configured webhooks are created or updated at startup, deleted when removed from configuration, and read-only through the API, except that `webhooks.update` may re-enable a disabled one.

| Option | Configuration | CLI | Behavior |
| --- | --- | --- | --- |
| Name | `{name}` key | `<name>` | Unique, at most 100 characters. |
| `Url` | `Url` | `--url` | Delivery target URL. Must use `https` and public addresses outside `development` unless private targets are allowed. |
| `Kind` | `Kind` | `--kind` | `events` (default) or `revalidate`. |
| `Events` | `Events` | `--event` | Event types for an `events` webhook: exact type, `prefix.*`, or `*`. Required in the API, defaults to `*` in configuration. Ignored for `revalidate`. |
| `Sites`, `Types`, `Locales` | Same names | `--site`, `--type`, `--locale` | Filters matched using [How filters match](/docs/ref/events#how-filters-match). |
| `Headers` | — | `--header`, `--no-headers` (update) | Extra request headers. Given headers replace the existing set. `--no-headers` sends an empty set. Values are never printed. |
| `Secret` | `Secret` (required) | — | `whsec_` followed by base64 of at least 24 bytes. Generated when omitted in the API and returned once. |
| `Include` | `Include` | `--include` | `document` includes the event's document in each delivery. Allowed only on `events` webhooks whose event patterns all match entry events. |
| `Where` | `Where` (JSON string) | `--where` | Query API `where` filter. Only events whose document matches are delivered. Requires `Include`. |
| `Select` | `Select` | `--select` | Query API `select` expression for the document's `body`. Requires `Include`. |
| `Visibility` | `Visibility` | — | `public` delivers only fields readable by anonymous visitors. Requires `Include`. Set via `dotnet aronia op webhooks.create` in the API. |

Outside `development`, or whenever `Aronia:Webhooks:AllowPrivateTargets` is explicitly `false`, `Url` must use `https` and cannot target private or loopback addresses unless `Aronia:Webhooks:AllowPrivateTargets` is enabled, or `Aronia:Webhooks:Endpoints:{name}:AllowPrivateTargets` is enabled for that configured webhook. When `Aronia:Webhooks:AllowPrivateTargets` is unset, private targets are allowed in `development` only. Webhook deliveries cannot target the Authoring API, and Aronia refuses those requests.

A configured webhook in `appsettings.json`:

```json
{
  "Aronia": {
    "Webhooks": {
      "Endpoints": {
        "search": {
          "Url": "https://search.example.com/hooks/aronia",
          "Secret": "whsec_...",
          "Events": ["entry.published", "entry.unpublished", "entry.visibilityChanged"],
          "Types": ["article"],
          "Include": "document",
          "Select": "heading,summary",
          "Visibility": "public"
        }
      }
    }
  }
}
```

Keep the secret out of the file. Set `Aronia__Webhooks__Endpoints__search__Secret` in the environment instead.

Source: https://getaronia.com/docs/ref/webhook-deliveries
