# Receive a webhook

Register a webhook endpoint for content events, verify delivery signatures, respond within the timeout, and test deliveries.

> **At a glance**
>
> You need an HTTP endpoint Aronia can reach and a CLI session with the `admin` scope for a user who holds `webhooks.manage`.
>
> - [Create the endpoint](/docs/how-to/receive-webhooks#create-the-endpoint) with `dotnet aronia webhooks create`, or under **System** then **Webhooks** in the admin, and save the signing secret immediately because it is printed once.
> - [Include the entry document](/docs/how-to/receive-webhooks#include-the-entry-document) with `--include document`, and optionally shape or filter it with `--select` and `--where`.
> - [Verify the signature](/docs/how-to/receive-webhooks#verify-the-signature) against the raw request body before parsing JSON, and reject timestamps more than five minutes off. `@aronia-cms/client` exports `verifyWebhook`.
> - [Answer in time](/docs/how-to/receive-webhooks#answer-in-time) by returning any `2xx` status within `Aronia:Webhooks:Timeout` (10 seconds by default), and deduplicate retries using `webhook-id`.
> - [Send a test](/docs/how-to/receive-webhooks#send-a-test) with `dotnet aronia webhooks test <id>`, then [check it worked](/docs/how-to/receive-webhooks#check-it-worked) with `dotnet aronia webhooks deliveries <id>`.

To receive Aronia webhooks, create a webhook that points at your endpoint, verify each request's signature, and answer before the timeout.

## What you need

- A running Aronia host.
- A URL the host can reach, using `https` outside `development`.
- A CLI session with the `admin` scope for a user who has the [`webhooks.manage`](/docs/ref/permissions#permissions) permission.

The exact delivery body, headers, signature format, retries, and endpoint options are in [Webhook deliveries](/docs/ref/webhook-deliveries). To choose between a webhook, an event handler, and a job, see [Webhooks](/docs/topics/webhooks).

## Create the endpoint

Create an `events` webhook with `dotnet aronia webhooks create`, or in the admin by opening [**System**](/docs/editor-guide/system#webhooks) and selecting **Webhooks**. Save the signing secret that the command prints, because Aronia prints it once and never shows it again.

```sh
dotnet aronia webhooks create site-rebuild \
  --url https://builds.example.com/hooks/aronia \
  --event changeset.published \
  --header "Authorization: Bearer $BUILD_HOOK_TOKEN"
```

`--event` takes one event type, a prefix such as `entry.*`, or `*`. Run `dotnet aronia webhooks events` to list every event type. Use `--site`, `--type`, and `--locale` to narrow which events match. Use `--header` to add a custom header to every request. Passing `--header` replaces the existing headers on the webhook, and `dotnet aronia webhooks update <id> --no-headers` clears them. Custom headers are bound to the target origin. If you change the URL's scheme, host, or port, pass the headers again or clear them, or the host refuses the update.

Outside `development`, the URL must use `https` and cannot target loopback or private addresses. To allow private targets, enable `Aronia:Webhooks:AllowPrivateTargets` globally or `Aronia:Webhooks:Endpoints:{name}:AllowPrivateTargets` for one webhook from configuration. Webhook deliveries cannot target the Authoring API.

You can also declare the webhook in configuration under `Aronia:Webhooks:Endpoints`. [Endpoint options](/docs/ref/webhook-deliveries#endpoint-options) lists every option, the example configuration, and the rules for configured webhooks.

### Include the entry document

To attach the entry document to each delivery, add `--include document`, and optionally shape it with `--select` and filter it with `--where`:

```sh
dotnet aronia webhooks create search-sync \
  --url https://hooks.example.com/articles \
  --event entry.published \
  --type article \
  --include document \
  --where '{"publishedOn":{"gte":"2026-01-01"}}' \
  --select 'heading,summary,publishedOn,author{name}'
```

The document is read by the actor who last saved the webhook's settings and is re-checked against that actor's rights on each send. [Documents in deliveries](/docs/ref/webhook-deliveries#documents-in-deliveries) explains `document`, `documentReason`, `documentWithheld`, and the `visibility: public` option.

### Receive revalidation deliveries

For a headless front end, create a `revalidate` webhook that points at its `/__aronia/revalidate` route:

```sh
dotnet aronia webhooks create revalidate \
  --kind revalidate \
  --url https://www.example.com/__aronia/revalidate
```

The `@aronia-cms/astro` and `@aronia-cms/tanstack-start` adapters expose `/__aronia/revalidate` and purge only the affected pages when a revalidate secret is configured with `ARONIA_REVALIDATE_SECRET` or `revalidateSecret`. Without a secret, the route answers `404`. [Revalidate webhooks](/docs/ref/webhook-deliveries#revalidate-webhooks) shows the delivered body and how tags are split into parts.

## Verify the signature

Every delivery is signed. Read the raw request body before parsing JSON, and check both the signature and the timestamp. The signature is HMAC-SHA256 over `{webhook-id}.{webhook-timestamp}.{body}`, keyed by the decoded base64 bytes after the `whsec_` prefix. [Signatures](/docs/ref/webhook-deliveries#signatures) lists the headers and the full format.

> **Warning: Verify the raw body and the timestamp before parsing**
>
> Verify the signature against the raw request body before parsing JSON, and reject any `webhook-timestamp` more than five minutes from the current time to prevent replay attacks.

Any Standard Webhooks library handles both checks.

In JavaScript, `verifyWebhook` from `@aronia-cms/client` checks the headers, timestamp, and signature with Web Crypto. It allows a 300-second tolerance by default, which you can change with `toleranceSeconds`, and throws `WebhookVerificationError` when verification fails:

```ts
import { verifyWebhook, WebhookVerificationError } from "@aronia-cms/client";

export async function POST(request: Request): Promise<Response> {
  const body = await request.text();
  try {
    await verifyWebhook(request.headers, body, { secret: process.env.ARONIA_WEBHOOK_SECRET! });
  } catch (error) {
    if (error instanceof WebhookVerificationError) return new Response(error.message, { status: 401 });
    throw error;
  }
  const message = JSON.parse(body);
  // message.type, message.data …
  return new Response(null, { status: 204 });
}
```

In C#, you can verify the signature with only the base library, shown here in an ASP.NET Core minimal API:

```csharp
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

app.MapPost("/hooks/aronia", async (HttpRequest request, IConfiguration configuration) =>
{
    using var reader = new StreamReader(request.Body, Encoding.UTF8);
    var body = await reader.ReadToEndAsync();
    if (!Verify(configuration["Aronia:WebhookSecret"]!, request.Headers["webhook-id"].ToString(),
            request.Headers["webhook-timestamp"].ToString(), request.Headers["webhook-signature"].ToString(), body))
    {
        return Results.Unauthorized();
    }
    var message = JsonNode.Parse(body)!;
    // message["type"], message["data"] …
    return Results.NoContent();
});

static bool Verify(string secret, string id, string timestamp, string signatures, string body)
{
    if (!long.TryParse(timestamp, out var seconds) || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) > 300)
    {
        return false;
    }
    var key = Convert.FromBase64String(secret["whsec_".Length..]);
    var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}"));
    var expected = Encoding.ASCII.GetBytes("v1," + Convert.ToBase64String(mac));
    return signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Any(s => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(s), expected));
}
```

A project that references Aronia can call `Aronia.Webhooks.WebhookSignature.Verify(secret, id, timestamp, signatures, body, now, tolerance)` instead.

## Answer in time

Return any `2xx` response. Any other status code, or no response within `Aronia:Webhooks:Timeout`, counts as a failed attempt. The default timeout is 10 seconds and covers both the request and reading the response. Redirects are not followed. Only the response status decides success or failure. A response body that does not finish within the timeout does not fail the attempt.

Delivery is at least once, and messages can arrive out of order while an earlier delivery is retrying. Use `webhook-id` to deduplicate and the event's `at` timestamp to order them. Failed attempts are retried with exponential backoff, and a webhook is disabled after repeated failures. [Retries and backoff](/docs/ref/webhook-deliveries#retries-and-backoff) lists the delays, default limits, and what happens after the last attempt.

## Send a test

Send a signed test message to the endpoint with its ID:

```sh
dotnet aronia webhooks test <id>
```

The command sends `{ "type": "webhook.test", "timestamp", "data": { "webhook", "name" } }` to either kind of webhook, signed the same way as a normal delivery, and shows the receiver's response.

## Check it worked

List your webhooks to find the webhook's ID, then inspect its deliveries:

```sh
dotnet aronia webhooks ls
dotnet aronia webhooks deliveries <id>
```

`webhooks ls` shows each webhook's kind, URL, events, and whether it is enabled. `webhooks deliveries <id>` shows recent deliveries with their state, attempts, and last response. The host stores the first 2 KB of each response. A successful test delivery shows a `2xx` response.

If a delivery failed, resend it, including a dead one, with the same message ID:

```sh
dotnet aronia op webhooks.redeliver
```

If the webhook was disabled after too many consecutive failures, re-enable it and reset its failure count:

```sh
dotnet aronia webhooks update <id> --enabled true
```

Source: https://getaronia.com/docs/how-to/receive-webhooks
