# Webhooks

Event and revalidation webhooks, document payloads, Standard Webhooks signing, and retries.

> **At a glance**
>
> Webhooks send signed HTTP `POST` notifications from Aronia's event log to another service. Use them when the code that reacts to content runs outside the CMS host instead of in a C# event handler or job.
>
> - [When to choose a handler, a job or a webhook](/docs/topics/webhooks#when-to-choose-a-handler-a-job-or-a-webhook) compares the three; an event handler often queues a job for slow work.
> - [Two webhook kinds](/docs/topics/webhooks#two-webhook-kinds): `events` for lifecycle notifications such as `entry.published` or `changeset.published`, and `revalidate` for batched cache tags sent to a headless front end's `/__aronia/revalidate` endpoint.
> - [Deliveries, signatures and safety](/docs/topics/webhooks#deliveries-signatures-and-safety): deliveries are at least once and out of order, so verify signatures, check timestamps, deduplicate with `webhook-id` and answer in time.
> - Outside `development`, URLs must use `https`, and loopback or private addresses need `Aronia:Webhooks:AllowPrivateTargets`; webhooks cannot target the Authoring API.
> - Restoring a production database into staging or local development holds back outbound deliveries until `dotnet aronia env adopt`.

Webhooks send signed HTTP `POST` notifications to another service whenever events commit to Aronia's event log. Use a webhook when the code that reacts to content runs outside the CMS host, for example to purge a front-end cache on publish or to rebuild a static site.

## When to choose a handler, a job or a webhook

| You need to… | Use |
| --- | --- |
| React to an event in C# inside the CMS host | An [event handler](/docs/topics/event-handlers) |
| Run slow or outbound work with retries, a timeout and a run record | A [background job](/docs/topics/jobs) |
| Notify another service, or purge a cache, without running C# in the host | A webhook |

An event handler often queues a job: the handler reacts quickly and the job does the slow work. A webhook replaces both when the receiving code lives outside Aronia.

## Two webhook kinds

A webhook is one of two kinds:

- `events` (the default) delivers one message per matching event, such as `entry.published`, `entry.*`, `changeset.published`, or `*`. You can filter by site, content type and locale. Run `dotnet aronia webhooks events` to list every available event type.
- `revalidate` delivers the cache tags of publishes, unpublishes, deletes, moves, `schema.applied`, `content.reset`, and other tag-carrying events, batched up to `Aronia:Webhooks:MaxTagsPerDelivery` (default `250`). Headless front ends use this to purge only the affected pages.

The [webhook deliveries reference](/docs/ref/webhook-deliveries) lists the exact body of each kind, document payloads, headers, signature format, retries and endpoint options. The [events reference](/docs/ref/events) lists every event type and its payload.

## Deliveries, signatures and safety

The `worker` role reads from the append-only event log and delivers webhooks at least once with exponential backoff. Every delivery is signed with Standard Webhooks headers. Delivery is at least once and messages can arrive out of order, so a receiver must verify the signature, check the timestamp, deduplicate with `webhook-id` and answer within the timeout.

[Receive a webhook](/docs/how-to/receive-webhooks) walks through the steps: creating the endpoint, verifying the signature with code, answering in time, sending a test and checking the delivery. Before you point a webhook at a service, know these safety rules:

- Outside `development`, the URL must use `https`, and loopback or private addresses need `Aronia:Webhooks:AllowPrivateTargets` (or `AllowPrivateTargets` on one configured webhook).
- A webhook delivery cannot target the Authoring API; Aronia refuses those requests.
- Restoring a production database into staging or local development holds back outbound deliveries until `dotnet aronia env adopt` runs; see [Restoring production databases safely](/docs/how-to/backups#what-restored-mode-holds-back).

[Retries and backoff](/docs/ref/webhook-deliveries#retries-and-backoff) covers failed attempts, dead deliveries and automatic disabling, and [Endpoint options](/docs/ref/webhook-deliveries#endpoint-options) covers the URL, filters, secret, document options and headers.

## Managing webhooks

Manage webhooks in `/admin` under **System → Webhooks**, with the [CLI](/docs/ref/cli), or declaratively under `Aronia:Webhooks:Endpoints`. Create one in the steps in [Receive a webhook](/docs/how-to/receive-webhooks#create-the-endpoint).

Source: https://getaronia.com/docs/topics/webhooks
