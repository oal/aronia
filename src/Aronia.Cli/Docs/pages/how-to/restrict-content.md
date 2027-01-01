# Restrict content

Set entry visibility in the admin, CLI, or MCP, create a read token, and pass visitor groups to the Query API from Razor or a headless front end.

> **At a glance**
>
> Aronia does not sign website visitors in: your front end handles visitor accounts, and Aronia narrows visitor groups to the read token's groups. In-process reads check visitor groups against the model's declared groups when the model declares any; the `Aronia-Visitor-Groups` header only narrows to groups the read token holds (declared-group checking happens when the token is minted). Keep the read token on the server and never send it to a browser.
>
> - Changing visibility needs `content.visibility`, and widening requires a dry-run confirm token when you [set an entry's visibility](/docs/how-to/restrict-content#set-an-entry-s-visibility); in the shared draft, changing a live entry publishes immediately.
> - Publishing fails with `referenceRestricted` if a required reference points to a more restricted target; see the [publishing check](/docs/how-to/restrict-content#publishing-check).
> - Create one server-side read token per site and narrow it per request with [the visitor header](/docs/how-to/restrict-content#the-visitor-header) (`Aronia-Visitor-Groups`).
> - In [your front end](/docs/how-to/restrict-content#pass-the-visitor-s-groups-from-your-front-end), always pass `visitor` on `@aronia-cms/client` (omitting it reads with all of the token's groups; the Astro and TanStack Start adapters instead fail closed, reading as an anonymous visitor without one), or map your own visitor auth scheme in Razor.

Restrict an entry so only signed-in visitors, or visitors in particular groups, can read it. Then let those visitors in from your front end, with a read token and the visitor's groups. This guide covers declaring groups in your model, setting an entry's visibility, and admitting readers. For how visibility works, see [Members-only content](/docs/topics/visibility).

## What you need

- The groups you name are declared in the model assembly. See [Declare groups in the model](/docs/how-to/restrict-content#declare-groups-in-the-model).
- Changing visibility needs the permission `content.visibility`.
- Creating a read token needs `tokens.manage`.
- Your front end signs visitors in with its own accounts. The CMS does not sign your visitors in.

## Declare groups in the model

Groups are declared once in the model assembly:

```csharp
[assembly: VisibilityGroup("members", Label = "Members", Description = "Paying subscribers")]
[assembly: VisibilityGroup("staff", Label = "Staff")]
```

Declared group names must be 1 to 64 ASCII characters, starting with a lowercase letter followed by ASCII letters, digits, or hyphens. `public`, `signedIn`, and `nobody` are reserved.

Group names passed in read tokens, content visibility, the visitor header, or Razor's visitor groups must also be ASCII: 1 to 64 printable ASCII characters with no spaces, `|`, `&`, or `,`. Non-ASCII names are refused with `usage`/`badInput` naming the invalid value.

To set the least restricted visibility of a content type, put `[Visibility]` on the type. It takes `Visibility.SignedIn` or declared groups, and an entry can narrow it, not widen it:

```csharp
[Page("report")]
[Visibility("members")]
public sealed partial record Report : IPage<Report>
{
    // ...
}
```

`[Visibility]` on a field of an entry type restricts that field only. In REST and other JSON documents, a reader without access gets the entry without the field: it is omitted rather than `null`. GraphQL and typed reads give `null` instead, or an empty list for a list. `Visibility.Nobody` makes a field authoring-only, even in a preview:

```csharp
[Page("article")]
public sealed partial record Article : IPage<Article>
{
    [Title]
    public required string Heading { get; init; }

    [Visibility("members")]
    public RichText? MembersNote { get; init; }

    [Visibility(Visibility.Nobody)]
    public string? EditorNote { get; init; }
}
```

[Members-only content](/docs/topics/visibility#declaring-groups-and-minimums) explains how declared and undeclared groups are checked, and [Field types and attributes](/docs/ref/field-types) lists where each attribute can go and the build errors (`ARN0036`) for a wrong one.

## Set an entry's visibility

In the admin, open the entry, choose **All fields** in the bar, and then the **Details** tab, to see who can read the entry: its own visibility, its type's minimum, and what it inherits from ancestor pages. Select **Change…** to allow everyone, signed-in visitors, or specific groups from your model. A file in the media library has the same **Details** tab. Restricted pages are marked in the page tree.

Outside the admin, use the `entries.setVisibility` operation with the entry ID and a list of targets (`["public"]`, `["signedIn"]`, or group names). From the CLI:

```sh
dotnet aronia op entries.setVisibility entry=0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90 visibility=members,staff --dry-run
```

Agents call the `set_entry_visibility` MCP tool. You can also pass `visibility` to `entries.create` and to `create` or `set` steps in a [plan](/docs/topics/plans) (`visibility: [members]`).

Visibility changes follow the same drafting rules as moves.

In a changeset (including an agent's changeset), the change is recorded in the changeset, reviewed with the other changes, and applied when the changeset publishes. Changeset review displays it as a separate row and highlights any widening.

In the shared draft, changing visibility on a live entry applies on the site immediately by publishing and purging the cache. On an entry that is not live yet, the new visibility applies when the entry first publishes.

A dry run lists the first 100 pages whose effective visibility changes (with the total in `count`). For a tree page, that list includes the entry and its placed child pages when their effective visibility changes. An entry masked by its type minimum or an ancestor may list none. Narrowing visibility applies without extra confirmation.

> **Warning: Widening needs the dry run's confirm token**
>
> **Widening** lets visitors read content they could not read before, so it requires the dry run's confirm token. Moving a *published* page under a more public parent also widens its visibility, so `entries.move` lists the affected pages and requires confirmation the same way. Moving an unpublished page just sets its drafted parent. Its visibility takes effect when it first publishes.

Changing visibility requires the `content.visibility` permission. The built-in `editor` and `admin` roles have it; `author` and `viewer` do not. The `content:write` scope covers it, so an agent can propose a change in its changeset for human review. Without this permission, the admin shows visibility as read-only. A [limited grant](/docs/ref/permissions) gives `content.visibility` only within its scope: a visibility change checks it where the entry is, a widening move checks it under the new parent, and widening found at publish checks it at the widening entry's place after the publish.

### Publishing check

Publishing checks one more rule: a required reference's target must be readable by everyone who can read the entry that refers to it. Publishing an entry with a required reference to a more restricted entry, or narrowing an entry that live entries require, is refused as `validation`/[`referenceRestricted`](/docs/ref/problems). Optional references are allowed, and read as `null` for readers who cannot see the target.

## Let readers in

Your front end signs visitors in with its own account system, then tells the Query API which groups each visitor belongs to.

### Read tokens

A read token (`arr_…`) reads one site on the Query API and includes the groups it can access. It can read `public` content, `signedIn` content, and content for its configured groups. Creating a read token requires `tokens.manage`. From the CLI, sign in with `dotnet aronia login --admin`, then run:

```sh
dotnet aronia op tokens.create kind=read name=web site=main groups=members,staff
```

The secret is shown once. Keep it on the server and do not send it to a browser.

### The visitor header

One read token serves every visitor. With each request, the front end sends `Aronia-Visitor-Groups` to narrow the token's access to the visitor's groups:

| Header | Reads as |
| --- | --- |
| `Aronia-Visitor-Groups: members, staff` | A signed-in visitor in those groups. Each must be one of the token's groups, or the request is `usage`/`badInput`: the header only ever narrows. |
| `Aronia-Visitor-Groups: signedIn` | A signed-in visitor in no group. An empty value means the same, but some HTTP clients drop empty headers. |
| `Aronia-Visitor-Groups: public` | An anonymous visitor: public content only. This also works on a private site, which needs the token. |
| No header | The token with all its groups. |

A preview token ignores the header and sees every visibility, except fields with `Visibility.Nobody`.

### Pass the visitor's groups from your front end

With `@aronia-cms/client`, send `Aronia-Visitor-Groups` automatically when you pass a `visitor` to a request or create a scoped client with `withVisitor`. Pass `{ groups: [...] }` for a signed-in visitor (use an empty array if they belong to no groups), or `null` for an anonymous visitor:

```ts
const member = cms.withVisitor({ groups: ["members"] });
const anonymous = cms.withVisitor(null);
```

The header is sent only when the client has a token.

> **Warning: Without a visitor, the token reads with all its groups**
>
> Without a `visitor`, a client using a read token reads with all of the token's groups, so always pass `visitor` when rendering for a visitor.

The Astro and TanStack Start adapters fail closed: without a `visitor`, every client they give you reads as an anonymous visitor, including `clientForRequest` in server routes and `Astro.locals.aronia.client` on prerendered pages. To read with all of the token's groups, ask for it with `withVisitor(undefined)`.

A signed-in visitor's requests skip the [page cache](/docs/topics/caching#what-is-never-cached). A cacheable answer returns `private, max-age=0`, and a non-cacheable or error answer returns `no-store` (a route's own `private`/`no-store` wins on a cacheable status).

> **TanStack Start**
>
> In TanStack Start, `aroniaHandler` takes the same `visitor` hook. It is asked once per request before the cache (also when a preview cookie is present; a valid preview still reads its token's stack), and a signed-in visitor's request neither reads from nor fills the shared page cache. Its final answer is `private, max-age=0` for a non-error answer unless already `private` or `no-store`; an error answer (status 400 or above except 404/410) is `no-store` unless already `no-store`. An answer to any request carrying a preview cookie is never public.
>
> The visitor reaches `loadPage` and `withRequest` of that request unless they name one themselves; a direct call can still pass `{ visitor }`:
>
> ```ts
> // src/server.ts
> const aronia = aroniaHandler({
>   visitor: (request) => {
>     const member = memberOf(request.headers.get("cookie"));
>     return member ? { groups: member.groups } : null;
>   },
> });
> ```

> **Astro**
>
> In Astro, pass `aroniaMiddleware` a `visitor` hook that reads your own sign-in state instead of trusting a request header:
>
> ```ts
> import { aroniaMiddleware } from "@aronia-cms/astro";
> import { cms } from "./cms";
> import { memberOf } from "./members"; // your own sign-in
>
> export const onRequest = aroniaMiddleware(cms, {
>   visitor: async (context) => {
>     const member = await memberOf(context.cookies);
>     return member ? { groups: member.groups } : null;
>   },
> });
> ```
>
> The Astro content loader has no visitor, so it reads as an anonymous visitor and excludes members-only pages from a static build.

> **Razor**
>
> In `Aronia.Razor`, map the request's user to groups with `RazorSiteOptions.VisitorGroups`. Return `null` for an anonymous visitor, and an empty list for one in no group. Sign visitors in with your own authentication scheme so they stay isolated from the CMS's editors:
>
> ```csharp
> using Microsoft.AspNetCore.Authentication;
>
> builder.Services.AddAuthentication().AddCookie("Visitors", cookie => cookie.LoginPath = "/sign-in");
>
> builder.AddAronia(cms => cms
>     // ...
>     .AddRazorSite<App>(site =>
>     {
>         site.VisitorGroups = async context =>
>         {
>             var visitor = await context.AuthenticateAsync("Visitors");
>             return visitor.Principal?.FindAll("group").Select(claim => claim.Value).ToList();
>         };
>         site.VisitorScheme = "Visitors";
>     }));
> ```
>
> When the model declares any groups, the groups you return must be declared in the model. Otherwise only the name rule applies: 1 to 64 ASCII characters without spaces, `|`, `&` or `,`. Responses read with visitor groups are not stored by a shared cache, and pages vary by `Cookie`.

Use the group names your model and read token use. If your sign-in provider uses other names, map them first. Reads for a visitor whose group name has a comma or space fail with an error.

For a complete example that passes the same session to the `visitor` hook and keeps member-owned rows in the host, see [Give members data of their own](/docs/how-to/members-data).

## Check it worked

1. Run the change with `--dry-run` first, and check the list of pages whose effective visibility changes.
2. In the admin, open the entry, **All fields**, and **Details**. It shows the entry's own visibility, its type's minimum, and what it inherits and from which page.
3. Read the entry as a visitor who is not in the group, and as a visitor who is. The first read is refused as `restricted`; see [Members-only content](/docs/topics/visibility) for the response. The second read returns the entry.

Source: https://getaronia.com/docs/how-to/restrict-content
