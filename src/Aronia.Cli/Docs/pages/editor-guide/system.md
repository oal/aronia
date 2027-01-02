# System

Webhooks and delivery logs, background jobs, parked event-handler failures, events, and sites.

**System** manages integrations and background work. It appears at the bottom of the panel for users with `webhooks.manage`, `jobs.run`, `handlers.manage`, or `audit.read` ([Permissions](/docs/ref/permissions#permissions)). Each tab requires its matching permission, except **Sites**, which needs no extra permission and also opens from **Settings**.

## Webhooks

> **Screenshot of the admin**
>
> 1. **New webhook…:** configure a target URL and the events to deliver.
> 2. **Webhooks:** lists each webhook's URL, subscribed events, and health, highlighting any that are failing. Open a webhook to edit it, send a test event, inspect deliveries, or redeliver a payload.

See [Webhooks](/docs/topics/webhooks) for payloads and [signature verification](/docs/how-to/receive-webhooks#verify-the-signature).

## Jobs

> **Screenshot of the admin**
>
> 1. **Jobs:** lists each background job with its schedule and latest run.
> 2. **Run now:** triggers a job manually, with validated JSON input if it accepts parameters. Destructive jobs warn before running and may require identity verification.

See [Jobs](/docs/topics/jobs) for how background jobs are defined and scheduled.

## Event handlers

> **Screenshot of the admin**
>
> 1. **Tabs:** switches between the System sections you have access to.
> 2. **Parked events:** events that failed processing and were set aside, along with their error details.
> 3. **Replay:** reruns a parked event. When a handler is blocked by a failing event or waiting on another operation, you can skip that event to park it and unblock the handler (the UI shows which state applies).

Monitor each [event handler](/docs/topics/event-handlers)'s subscribed events, kinds, cursor lag, parked failures, replays, and skips.

## Events

The **Events** tab (requires `audit.read`) shows the event log newest first, 20 items at a time with **Show more**. Each row shows what happened, who triggered it, when it occurred, and links to the related entry and request. Click any row to expand the raw event type, retention policy, exact timestamp, and JSON payload; multiple rows can stay open at once.

Filters live in the panel and persist in the URL:

- **Type:** filter by a single event type or group. The admin uses editorial labels such as "Request published" for events the CLI and API call `changeset.published`.
- **Who:** `me` or a user ID.
- **Through:** the client used, such as `aronia-assistant`.
- **Entry ID** and **Request ID**.
- **From:** start date, beginning at midnight in your local time zone.

Readers scoped to specific sites see only events for accessible requests and entries, plus platform events that name neither. For scoped readers, `changeset.published` payloads strip unreadable entries down to ID and type, and `changeset.failed` omits their paths. See [Events](/docs/ref/events#reading-the-log) and [Security](/docs/topics/security) for the full rules.

## Sites

**Sites** displays each site's configuration on this host: ID, name, locales, origin, aliases, preview URL, and search-engine indexing status. It flags missing origins or preview URLs and names the configuration key to set. These values come from the content model and [host configuration](/docs/ref/configuration#sites-aronia-sites-site) and are read-only here.

Source: https://getaronia.com/docs/editor-guide/system
