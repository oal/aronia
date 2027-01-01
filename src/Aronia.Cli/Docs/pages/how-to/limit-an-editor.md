# Limit an editor to part of the site

Scope a user's role to a specific site, page subtree, content type, language, or their own entries, and verify their access.

> **At a glance**
>
> Grant limits restrict a role to one site, a page and its descendants, specific content types, specific locales, or entries the user created. See [Permissions and scopes](/docs/ref/permissions) to configure what a role itself can do.
>
> - Limits on one grant combine with `AND`, and separate grants combine with `OR`. A site limit narrows reading as well; subtree, type, locale, and own-entry limits restrict only writes.
> - Pass `--grant "role,site=main,subtree=<page id>"` to `users invite` or `users set-roles`, or configure `Aronia:Access:Grants:{name}` alongside `Roles`. `set-roles` replaces existing grants.
> - A locale limit does not cover invariant fields, tree placement, moves, or deletes. Entries without a route, such as authors and tags, need a `types=` limit, and shared entries need a grant without a site limit.
> - A limited grant confers content permissions only, never platform permissions such as `users.manage` or `schema.apply`, even with the `admin` role. You can only grant access that your own grants include.
> - Verify effective access with `dotnet aronia whoami` and `access.mine`. See [Grant limits](/docs/ref/permissions#grant-limits) for every limit key and rule.

Restrict a user's role to a single site, a page subtree, specific content types, specific locales, or only the entries they create. You can create and update limited grants in the CLI, the admin, or configuration, then verify what the user can access.

For the permission model and how limits combine, see [Identity, access, and security](/docs/topics/security). For every permission, built-in role, grant key, and scope, see [Permissions and scopes](/docs/ref/permissions#grant-limits).

## What you need

- A session with permission to manage roles. Sign in with `dotnet aronia login --admin`, or open **People** in `/admin` as an administrator. Managing roles requires `roles.manage` plus every permission the role grants, except `assistant.use` and `statistics.read`.
- The starting page ID, if you plan to use a subtree limit. Run `dotnet aronia tree main` to list pages and their IDs.
- An existing role. Use a built-in role (`admin`, `editor`, `author`, or `viewer`) or a custom role defined under `Aronia:Access:Roles`. See [Custom roles](/docs/ref/permissions#custom-roles).

## How the limits combine

A grant assigns a role within specific limits. Every limit on a single grant applies at the same time, while separate grants for the same user add together. For example, a blog author who also manages tags holds two grants: `author` under the blog's page, and `author` for the `author` and `tag` types.

A site limit restricts both reading and editing. Subtree, type, locale, and own-entry limits restrict only what the user can change. The user can still read the rest of the site and pick references outside their scope.

- A locale limit does not cover data shared across every locale, such as invariant fields, the page's place in the tree, or deleting and moving it.
- Entries without a route, such as authors and tags, are not under any page, so give them a `types=` grant instead of a `subtree=` grant.
- Shared entries belong to no site, such as authors reused across [several sites](/docs/topics/sites). Because editing a shared entry affects every site that uses it, a site-limited grant cannot edit them. Use a grant without a site limit, such as `editor,types=author`, to allow editing shared entries. Site-limited users can still read and pick shared entries. In the admin, these entries open read-only with an explanation.

[Permissions and scopes](/docs/ref/permissions#grant-limits) lists each key and the full rules for changesets, filtered operations, and delegating grants.

## Give a limited grant

1. Find the page ID for a subtree limit:

   ```sh
   dotnet aronia tree main
   ```
2. Invite someone with a limited grant, or change an existing user's assigned grants. For example, let Kari edit and publish the blog section, and let Ola translate into Norwegian:

   ```sh
   dotnet aronia users invite kari@example.com --grant "editor,site=main,subtree=0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"
   dotnet aronia users set-roles ola@example.com --grant "editor,site=main,locales=nb"
   ```

   Pass the role first in `--grant`, followed by any limits: `site=`, `subtree=` with a page ID, `types=`, `locales=`, and `own`. Separate multiple values in `types=` or `locales=` with `|`. You can repeat `--grant`. Running `set-roles` replaces the user's assigned grants with the roles and grants you pass, while keeping roles from configuration and identity providers.
3. To use the admin instead of the CLI, open **People** and edit the user's roles and grants. The admin lets you pick a subtree page from the first three levels of the tree. For a deeper page, use the CLI or API.
4. To declare the same grant in configuration, put the limits next to `Roles`:

   ```json
   {
     "Aronia": {
       "Access": {
         "Grants": {
           "ola": { "User": "ola@example.com", "Roles": [ "editor" ], "Site": "main", "Locales": [ "nb" ] }
         }
       }
     }
   }
   ```

   [Configuration](/docs/ref/configuration#access-and-approvals-aronia-access-aronia-approvals) lists the grant keys and defaults. [Grants](/docs/ref/permissions#grants) describes the three sources of grants and how to set them with environment variables.

## What a limited grant allows

A limited grant gives content permissions only. It never includes platform permissions such as `users.manage` or `schema.apply`, even when assigned the `admin` role. It can include `content.*`, `changesets.approve`, `assets.upload`, `assistant.use`, `statistics.read`, and field permissions. It can also include `forms.readSubmissions`, but only when named directly in the role rather than through a limited `*` or `admin`.

You can only give a grant that one of your own grants contains. A grant limited to own entries (`own`) covers no other grant, so it cannot be delegated.

Changesets follow the site limit:

- A changeset with entries only in other sites is hidden from the user. Operations targeting it return `not_found`, and lists omit it. A changeset stays visible when it has no entries, holds an entry in a readable site, holds a shared entry, or when the user owns or wrote to it. Published and abandoned changesets keep the sites they had when they ended, which populate `sites` and the `site` filter.
- The changeset's owner, or a grant with `content.write` in one of its sites, can edit its title and description.
- A reviewer must be able to read every site the changeset touches to approve it. Otherwise, the host refuses the approval before recording anything.
- Scheduled publishes, runs, and webhooks re-check the actor's current access and rights at execution time. They fail or stop if the actor can no longer act or has lost the needed rights.

[Rules for limited grants](/docs/ref/permissions#rules-for-limited-grants) has the complete rules for changesets, events, history, sync, and stored run results.

## Check it worked

1. Run `dotnet aronia whoami` to see the signed-in actor, its scopes, and its permissions.
2. Run `dotnet aronia op access.mine` to see effective permissions per site and content type, with any limited grants.
3. Sign in as the limited user and confirm that entries outside their scope are read-only in the admin, and that entries in other sites are not listed.

Source: https://getaronia.com/docs/how-to/limit-an-editor
