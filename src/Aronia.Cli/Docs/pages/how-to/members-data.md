# Give members data of their own

Store per-member rows in the host, call them from TanStack Start with a short-lived signed token, and pass the session's groups to the visitor hook.

> **At a glance**
>
> The front end owns sign-in. A server function signs a five-minute JWT identifying the member, and the host verifies it with ASP.NET Core JWT bearer authentication under its own scheme.
>
> - The host reads the member ID only from the verified token's `sub` claim and [rate-limits each member](/docs/how-to/members-data#6-rate-limit-each-member) under that claim.
> - The same session supplies `aroniaHandler`'s `visitor` hook with its groups. A [preview](/docs/how-to/members-data#2-give-the-visitor-hook-the-session-s-groups) ignores them.
> - Keep the private key, session secret, and CMS read token in server-only files, and protect write server functions with TanStack Start's CSRF middleware.
> - A row whose entry is unpublished or deleted drops out of the host's query immediately. Delete rows with an event handler if you want them removed from the table.

Store per-member data, such as a list of saved articles, in your app's tables inside the Aronia host. Your TanStack Start front end handles sign-in and sessions, calls host endpoints with a short-lived signed token identifying the member, and passes the session's groups to Aronia through the `visitor` hook.

The examples reuse `Article` and `MainSite` from [Query published content from EF Core](/docs/how-to/ef-core) and the `members` group from [Restrict content](/docs/how-to/restrict-content).

```mermaid
sequenceDiagram
    accTitle: Calls that store a member's data
    accDescr: The browser calls a TanStack Start server function with its session. The server function signs a short-lived member token and calls the host. The host verifies the token, rate-limits by member, and joins the member's rows with published articles.
    participant B as Browser
    participant F as TanStack Start server
    participant H as Aronia host

    B->>F: Call a server function (session cookie)
    F->>F: Check the session and sign a 5-minute token
    F->>H: GET or POST /api/members/saved (Bearer token)
    H->>H: Verify the token, rate-limit by member
    H-->>F: The member's rows joined with published articles
    F-->>B: Rows or a status
```

## What you need

- A host with the [EF Core bridge](/docs/how-to/ef-core) configured and your own `DbContext`.
- A TanStack Start front end with your own sign-in flow that stores the member and their groups in a session.
- The `Microsoft.AspNetCore.Authentication.JwtBearer` package in the host, version 10.0.x on .NET 10.
- `jose` or another library that signs RS256 tokens in the front end.
- A site read token scoped to the visibility groups your content uses, stored on the front-end server. [Restrict content](/docs/how-to/restrict-content) shows how to create it.

## 1\. Give the host a table for the member's rows

Add an entity that names the member and links to an entry with `Ref<T>`:

```csharp
// SavedArticle.cs
using Aronia;

public sealed class SavedArticle
{
    public Guid Id { get; set; }
    public string MemberId { get; set; } = "";
    public Ref<Article> Article { get; set; } = null!;
    public DateTime SavedAt { get; set; }
}
```

Add it to your `DbContext`:

```csharp
// ShopDb.cs
public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<SavedArticle> SavedArticles => Set<SavedArticle>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("shop");
        modelBuilder.Entity<SavedArticle>(saved =>
        {
            saved.ToTable("saved_articles");
            saved.HasKey(s => s.Id);
            saved.Property(s => s.MemberId).HasMaxLength(100);
            saved.HasIndex(s => new { s.MemberId, s.Article }).IsUnique();
        });
    }
}
```

`Ref<Article>` maps to a `uuid` column on PostgreSQL and a lowercase UUID `TEXT` column on SQLite, with no foreign key into Aronia's schema. The unique index on `MemberId` and `Article` prevents a member from saving the same article twice.

Store `SavedAt` as a UTC `DateTime` if you use SQLite. SQLite cannot sort `DateTimeOffset` columns, so ordering by one throws `NotSupportedException`. [Query published content from EF Core](/docs/how-to/ef-core) shows how to connect your `DbContext` to Aronia on PostgreSQL or SQLite and run migrations.

## 2\. Give the visitor hook the session's groups

Your sign-in flow owns the session. The examples use a signed `HttpOnly` cookie named `member_session` with `SameSite=Lax` and `Secure` in production. It carries the member's ID and the visibility groups the site recognizes:

```ts
// src/server/session.server.ts
export interface Member {
  id: string;
  groups: string[];   // ["members"] for a member, [] for a signed-in visitor in no group
}

export function readMemberSession(value: string | undefined): Member | null { /* verify your session */ }

export function cookieValue(cookieHeader: string | null, name: string): string | null {
  for (const part of (cookieHeader ?? "").split(";")) {
    const [key, ...rest] = part.trim().split("=");
    if (key === name) return rest.join("=");
  }
  return null;
}

export function memberOfRequest(request: Request): Member | null {
  return readMemberSession(cookieValue(request.headers.get("cookie"), "member_session"));
}
```

Pass the session's member to `aroniaHandler`:

```ts
// src/server.ts
import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
import { aroniaHandler } from "@aronia-cms/tanstack-start/server";
import { memberOfRequest } from "./server/session.server";

const aronia = aroniaHandler({
  visitor: (request) => {
    const member = memberOfRequest(request);
    return member ? { groups: member.groups } : null;
  },
});

export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
```

Return `{ groups: [...] }` for a signed-in visitor and `null` for an anonymous one. The hook runs once per request before the page cache. Requests from signed-in visitors bypass the shared page cache and return `Cache-Control: private, max-age=0` (or `no-store` on error). [Restrict content](/docs/how-to/restrict-content) covers the visitor header and the adapter's options.

Requests with a preview cookie still run the hook so the response stays private, but a valid preview reads from the preview token's stack instead of the visitor's groups. The preview token ignores `Aronia-Visitor-Groups` and sees all visibility levels except `Visibility.Nobody`. As a result, visitor groups never change what a preview shows, and a preview never widens a published read.

## 3\. Sign a short-lived token that names the member

The front end signs a token whose `sub` claim is the member's ID. Keep the private key in the server environment only:

```ts
// src/server/members.server.ts
import { SignJWT, importPKCS8 } from "jose";

const ISSUER = "https://app.example.com";
const AUDIENCE = "https://cms.example.com";
const HOST_URL = (process.env["ARONIA_URL"] ?? "http://localhost:5180").replace(/\/$/, "");

let privateKey: Promise<CryptoKey> | null = null;

export async function memberToken(memberId: string): Promise<string> {
  const pem = process.env["MEMBERS_PRIVATE_KEY"];
  if (!pem) throw new Error("Set MEMBERS_PRIVATE_KEY to the PEM private key.");
  privateKey ??= importPKCS8(pem, "RS256");
  return new SignJWT({})
    .setProtectedHeader({ alg: "RS256" })
    .setSubject(memberId)
    .setIssuer(ISSUER)
    .setAudience(AUDIENCE)
    .setIssuedAt()
    .setExpirationTime("5m")
    .sign(await privateKey);
}

export async function callMembersApi(memberId: string, path: string, init: RequestInit = {}): Promise<Response> {
  const token = await memberToken(memberId);
  const headers = new Headers(init.headers);
  headers.set("Authorization", `Bearer ${token}`);
  return fetch(`${HOST_URL}/api/members/saved${path}`, { ...init, headers });
}
```

`setSubject` takes the member ID from the session, never from request input. Each token expires after five minutes and is signed fresh for every request. The issuer and audience are fixed strings known to both servers. `MEMBERS_PRIVATE_KEY` holds the PEM private key in the front-end server's environment. The host holds only the public key.

Call the host from server functions that read the session first:

```ts
// src/server/members.ts
import { createServerFn } from "@tanstack/react-start";
import { getCookie } from "@tanstack/react-start/server";
import { callMembersApi } from "./members.server";
import { readMemberSession, type Member } from "./session.server";

function currentMember(): Member {
  const member = readMemberSession(getCookie("member_session"));
  if (!member) throw new Error("Sign in first.");
  return member;
}

export const getSavedArticles = createServerFn({ method: "GET" }).handler(async () => {
  const member = currentMember();
  const response = await callMembersApi(member.id, "");
  if (!response.ok) throw new Error(`The members API answered ${response.status}.`);
  return { member, saved: await response.json() };
});

export const saveArticle = createServerFn({ method: "POST" })
  .validator((data: unknown) => {
    const articleId = (data as { articleId?: unknown } | null)?.articleId;
    if (typeof articleId !== "string" || !/^[0-9a-f-]{36}$/i.test(articleId)) throw new Error("articleId must be a UUID.");
    return { articleId };
  })
  .handler(async ({ data }) => {
    const member = currentMember();
    const response = await callMembersApi(member.id, `/${data.articleId}`, { method: "POST" });
    if (!response.ok) throw new Error(`The members API answered ${response.status}.`);
    return { ok: true };
  });
```

Write `removeSavedArticle` the same way, sending `{ method: "DELETE" }` to `/${data.articleId}`. Check sign-in inside every server function that touches member data. A route's `beforeLoad` or a hidden button does not stop a direct request to the server function's URL.

## 4\. Verify the token in the host

Add the `Microsoft.AspNetCore.Authentication.JwtBearer` package to the host. Register a scheme named `Members` and a policy that uses it:

```csharp
// Program.cs
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

var rsa = RSA.Create();
rsa.ImportFromPem(builder.Configuration["Members:PublicKey"]
    ?? throw new InvalidOperationException("Set Members:PublicKey to the PEM public key that verifies member tokens."));

builder.Services.AddAuthentication()
    .AddJwtBearer("Members", options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = "https://app.example.com",
            ValidAudience = "https://cms.example.com",
            IssuerSigningKey = new RsaSecurityKey(rsa),
            ValidAlgorithms = ["RS256"],
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Members", policy => policy.AddAuthenticationSchemes("Members").RequireAuthenticatedUser());
```

- `ValidIssuer` and `ValidAudience` must match the token's `iss` and `aud` claims from `setIssuer` and `setAudience`.
- `IssuerSigningKey` is the RSA public key from `Members:PublicKey`. Set it from user secrets or an environment variable such as `Members__PublicKey="$(cat members-public.pem)"`. The private key stays on the front end.
- ASP.NET Core checks token lifetime by default (`ValidateLifetime` and `RequireExpirationTime`). `ClockSkew` trims the default five-minute grace period to 30 seconds, so expired tokens are rejected with `401` almost immediately.
- `ValidAlgorithms` accepts only `RS256`, the algorithm the front end signs with.
- `MapInboundClaims = false` keeps the JWT's `sub` claim under that name, so `FindFirst("sub")` finds the member ID.
- The `Members` policy applies the `Members` scheme only to endpoints that opt into it. Add both registrations yourself. Aronia registers no default ASP.NET Core authentication scheme and does not call `AddAuthorization`. Aronia's admin sign-in uses its own session cookie (`aronia_session`) and OIDC schemes (`aronia.oidc`).

## 5\. Map the endpoints

```csharp
// MemberEndpoints.cs
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Aronia;
using Aronia.EntityFrameworkCore;
using MembersSample.Model;
using Microsoft.EntityFrameworkCore;

namespace MembersSample.Cms;

public static class MemberEndpoints
{
    public static void MapMembers(this WebApplication app)
    {
        var saved = app.MapGroup("/api/members/saved").RequireAuthorization("Members").RequireRateLimiting("members");

        saved.MapGet("/", async (ClaimsPrincipal user, ShopDb db, CancellationToken ct) =>
        {
            var memberId = MemberId(user);
            var rows = await (
                from row in db.SavedArticles
                where row.MemberId == memberId
                join article in db.Published<Article>(MainSite.Definition, "en") on row.Article equals article.Id
                orderby row.SavedAt descending
                select new { row.Id, Article = row.Article.Id, Heading = article.Field(a => a.Heading), row.SavedAt }
            ).ToListAsync(ct);
            return rows;
        });

        saved.MapPost("/{id:guid}", async (Guid id, ClaimsPrincipal user, ShopDb db, CancellationToken ct) =>
        {
            var memberId = MemberId(user);
            var article = new Ref<Article>(id);
            if (!await db.Published<Article>(MainSite.Definition, "en").AnyAsync(a => a.Id == article, ct))
            {
                return Results.NotFound();
            }
            if (await db.SavedArticles.AnyAsync(s => s.MemberId == memberId && s.Article == article, ct))
            {
                return Results.NoContent();
            }
            db.SavedArticles.Add(new SavedArticle
            {
                Id = Guid.CreateVersion7(),
                MemberId = memberId,
                Article = article,
                SavedAt = DateTime.UtcNow,
            });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Another request saved the same article first.
                db.ChangeTracker.Clear();
            }
            return Results.NoContent();
        });

        saved.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, ShopDb db, CancellationToken ct) =>
        {
            var memberId = MemberId(user);
            var article = new Ref<Article>(id);
            var deleted = await db.SavedArticles
                .Where(s => s.MemberId == memberId && s.Article == article)
                .ExecuteDeleteAsync(ct);
            return deleted == 0 ? Results.NotFound() : Results.NoContent();
        });
    }

    private static string MemberId(ClaimsPrincipal user) =>
        user.FindFirstValue(JwtRegisteredClaimNames.Sub)
        ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new InvalidOperationException("The member token has no sub claim.");
}
```

- `MemberId` reads `sub` from the verified `ClaimsPrincipal`. The endpoints never read a member ID from the URL, query string, or body.
- `GET` joins `SavedArticles` with `db.Published<Article>(MainSite.Definition, "en")` on `Article`. `Published` returns only live documents, so unpublished or deleted articles drop out of the results immediately. By default it returns only public articles. For a restricted article, check the visitor's groups and pass `Reader.WithGroups(groups)`, as [Add likes and other counters](/docs/how-to/likes-and-counters) shows.
- `POST` checks `Published<Article>` first, returning `404` for an unknown or unpublished ID. It stores the member ID from the token, a new `Guid.CreateVersion7()` ID, and the server's UTC timestamp. Catching `DbUpdateException` handles concurrent saves of the same article hitting the unique index.
- `DELETE` filters by both member ID and article ID, so one member cannot delete another member's row.

## 6\. Rate-limit each member

Aronia's built-in rate limits cover Aronia's own endpoints, not endpoints you map yourself. Register ASP.NET Core's rate limiter:

```csharp
// Program.cs
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("members", context =>
    {
        var memberId = context.User.FindFirst("sub")?.Value;
        var key = memberId is null ? $"anonymous:{context.Connection.RemoteIpAddress}" : $"member:{memberId}";
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = memberId is null ? 20 : 60,
            Window = TimeSpan.FromMinutes(1),
        });
    });
});
```

Add the middleware before the endpoints, in this order:

```csharp
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapAronia();
app.MapMembers();
```

The `Members` policy authenticates requests with the `Members` scheme, so `context.User` in the rate-limit partition holds the verified `sub` claim. Every request for a given member shares the `member:<sub>` partition regardless of IP address, while other members get separate partitions. Requests without a valid token fail with `401` in authorization before reaching the endpoint. Behind a reverse proxy, configure `Aronia:ForwardedHeaders` as shown in [Deploy to production](/docs/how-to/deploy) so the anonymous fallback uses the client's IP address.

## 7\. Protect writes from other sites

Add TanStack Start's CSRF middleware for server functions in `src/start.ts`:

```ts
// src/start.ts
import { createCsrfMiddleware, createStart } from "@tanstack/react-start";

const csrfMiddleware = createCsrfMiddleware({
  filter: (ctx) => ctx.handlerType === "serverFn",
});

export const startInstance = createStart(() => ({
  requestMiddleware: [csrfMiddleware],
}));
```

`createCsrfMiddleware` checks `Sec-Fetch-Site` (default `same-origin`), then `Origin`, then `Referer` on every server function request. Cross-site requests receive `403 Forbidden` before the handler runs.

TanStack Start installs this middleware by default when `src/start.ts` is absent. Creating `src/start.ts` replaces that default, so include it explicitly.

A signed-in browser's request to a write server function also carries the session cookie. Use `createServerFn({ method: "POST" })` for writes, set the session cookie with `HttpOnly`, `SameSite=Lax` or `Strict`, and `Secure` in production, and verify the session inside the handler as `currentMember` does.

## 8\. Handle unpublished and deleted entries

Rows in your table have no foreign key into Aronia's tables, so they remain when an article is unpublished or deleted.

The `GET` join with `db.Published<Article>` stops returning those rows immediately, because unpublished and deleted entries have no published document. The `POST` check also refuses them with `404`. The member's list hides the article without any cleanup.

To delete the rows as well, add an event handler:

```csharp
// PurgeSavedOnEntryRemoved.cs
using Aronia;
using Aronia.Events;
using Microsoft.EntityFrameworkCore;

namespace MembersSample.Cms;

public sealed class PurgeSavedOnEntryRemoved : IEventHandler
{
    public static EventHandlerDefinition Definition => new("members.purge-saved", ["entry.unpublished", "entry.deleted"]);

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        if (e.Event.EntryId is not { } entryId)
        {
            return;
        }
        var db = context.Services.GetRequiredService<ShopDb>();
        var article = new Ref<Model.Article>(entryId);
        await db.SavedArticles.Where(s => s.Article == article).ExecuteDeleteAsync(cancellationToken);
    }
}
```

Register it with `.AddEventHandler<PurgeSavedOnEntryRemoved>()` in `AddAronia`.

Read the entry ID from `e.Event.EntryId`; `EntryUnpublishedPayload` and `EntryLifecyclePayload` do not include it. Handlers run on the worker after the write commits, with at-least-once delivery (see [Event handlers](/docs/topics/event-handlers)). `entry.unpublished` can fire more than once for the same entry when parts or locales are unpublished separately.

`entry.deleted` can be followed by `entry.restored` if an editor restores the entry. Deleting rows on `entry.deleted` removes them permanently. If a restored article should keep its members' saved rows, leave the rows in place and let the join hide the article while it is deleted, or mark the rows instead of deleting them.

## 9\. Keep tokens and keys on the server

- Put session helpers, member token signing, and the CMS client in `*.server.ts` files, or import them only from server functions. TanStack Start's import protection refuses to import `*.server.ts` files from client code.
- `MEMBERS_PRIVATE_KEY`, `SESSION_SECRET`, `ARONIA_READ_TOKEN`, and `ARONIA_URL` belong in the front-end server environment. Do not prefix them with `VITE_`, and never return them from a server function or loader.
- The host's `Members:PublicKey` is a public key. Keep the private key and the CMS read token off the browser as well.
- After a production build, check that the client bundle contains none of them:

```sh
grep -rl "BEGIN PRIVATE KEY\|arr_" dist/client
```

This prints nothing when secrets stay on the server.

## 10\. App table in the host or in the front end's own database

Both storage locations work for member data. Choose based on how your app queries it.

In the host, as shown in this guide, one database holds both content and app rows. The EF Core bridge joins them in one SQL query, `Published<T>` checks existence and visibility, and event handlers react to publish, unpublish, and delete events. Choose this when rows reference entries, need SQL joins, reports, or admin screens, or when multiple clients read the same rows. The trade-off is maintaining an authenticated API between the front end and the host (the member token and endpoints above).

In the front end's own database, a server function reads and writes your database right beside the session, with no second API between servers. Read content by ID through the Query API: `cms.entry(id, { type: "article" })` for one entry, or `cms.entries("article", { where: { id: { in: ids } } })` for up to 100 entries (see [Query API](/docs/ref/query-api)).

Pass the visitor with `withRequest(cms, ...)` or `cms.withVisitor(...)` so restricted entries stay restricted and previews work. Choose this when the data is small, belongs to one member's screen, and needs no SQL join with content or content lifecycle events. Back up this database yourself, because [`storage.backup`](/docs/ref/handlers-and-jobs#aronia-s-own-jobs) copies only Aronia's database.

## 11\. How to test it

Start the host with the public key and the front end with its secrets:

```sh
# host
Members__PublicKey="$(cat members-public.pem)" dotnet run --project MembersSample.Cms

# front end (a production build; the development server works the same way)
ARONIA_URL=http://localhost:5180 \
ARONIA_READ_TOKEN=arr_... \
SESSION_SECRET="$(openssl rand -hex 32)" \
MEMBERS_PRIVATE_KEY="$(cat members-private.pem)" \
pnpm start
```

Then verify each behavior:

1. A request without a token is refused by the host:

   ```sh
   curl -i http://localhost:5180/api/members/saved/
   ```

   The host returns `401 Unauthorized` with `WWW-Authenticate: Bearer`.
2. A token with the wrong audience, an expired token, and a malformed token also return `401`.
3. In the front end, sign in as `member-a`, save an article, and check the list. Sign in as `member-b` in another browser context and confirm the list is empty. Each member sees only their own rows.
4. Rate limits follow the token. Sign a token for `member-a` and send 61 `GET` requests within a minute. The first 60 return `200`, the 61st returns `429`, and `member-b`'s next request still returns `200`.
5. Unpublish the saved article with `dotnet aronia unpublish <id>`. The member's list becomes empty, the event handler deletes the row, and `POST /api/members/saved/<id>` returns `404`. Publish it again to continue.
6. Replay a `POST` to a server function with the member's cookie and `Origin: https://evil.example`. The front end returns `403 Forbidden`. A request with no `Origin`, `Referer`, or `Sec-Fetch-Site` header also returns `403`. With `Origin: http://localhost:3000`, the request reaches the function.
7. Call a protected server function without the session cookie. It fails with `Sign in first.` and returns no rows.
8. Open a preview link while signed out. The members-only fields appear because a preview reads the preview token's stack and ignores visitor groups.

For automated tests, [Test your site](/docs/how-to/testing) covers `AroniaTestHost`, event handlers, and custom endpoints. `AroniaTestHost` maps only `MapAronia()`, so register your endpoints as an `IAroniaEndpoints` singleton in `configure`, or start the host, to test them. [Test a front end with Playwright](/docs/how-to/test-a-front-end) covers the browser flow with `@aronia-cms/testing`.

Source: https://getaronia.com/docs/how-to/members-data
