# Review and publish

Inspect the agent's diff, preview it on the site, and publish the changeset.

> **At a glance**
>
> An open, in-review, or approved changeset can be diffed, previewed on the live front end, and then published atomically or discarded; a scheduled one can also be diffed and previewed. On a host running the worker role, a scheduled changeset publishes when due if it still validates then; otherwise it goes to `failed`.
>
> - Run `dotnet aronia cs ls` and `dotnet aronia cs diff <changeset> --all` to [inspect the diff](/docs/tutorial/review-and-publish#inspect-the-diff) across every modified entry and field.
> - With `dotnet aronia cs preview <changeset>`, sites with a preview address get a shareable link (otherwise only a token) to [preview it on the site](/docs/tutorial/review-and-publish#preview-it-on-the-site); the link expires after 1 hour by default, and a front end wired with the preview bridge refreshes when the agent edits again.
> - Run `dotnet aronia cs publish <changeset>` as yourself (using `ARONIA_AGENT=0` inside an agent session) or `cs abandon` to [publish or discard](/docs/tutorial/review-and-publish#publish-or-discard) after confirmation. Unschedule a scheduled changeset first, then publish or abandon it.
> - For [approvals in production](/docs/tutorial/review-and-publish#approvals-in-production), when an agent *client* publishes in production, it must first request a review and a human approves in the admin UI with a recent step-up (passkey or provider MFA); any edit after approval invalidates it. A person publishing the same changeset as themselves needs no approval unless `Aronia:Approvals:AgentChangesets` is on.

The agent's revision is now staged in its own changeset. You can inspect the diff, preview it on the site, and decide whether to publish or discard it.

## Inspect the diff

List active changesets (anything not published or abandoned). The agent's work appears as an `agent` changeset in state `open`, `in_review`, `approved`, `scheduled`, `publishing`, or `failed`. Then inspect what publishing it would change:

```sh
dotnet aronia cs ls
dotnet aronia cs diff <changeset>
```

`cs diff` prints the first page of entries, each modified field before and after.

> **Note: cs diff shows only the first 50 entries by default**
>
> By default, `cs diff` prints only the first page, 50 entries. Pass `--all` to `cs diff` to read every page.

Pass `--all` to `cs ls` if you also want to see published and abandoned changesets.

## Preview it on the site

Generate a [preview link](/docs/topics/preview) to view the front end with the changeset overlaid on top of the shared drafts over published content. Pass `--no-shared` to preview over published content only. Only someone with the link sees those changes. With the default preview URL, the link opens the home page, so navigate to `/hello` from there; if the site has no preview URL, `cs preview` prints only the token:

```sh
dotnet aronia cs preview <changeset>
```

If the agent makes further edits while you have the preview open, the preview refreshes automatically. Razor and Astro pages reload, and TanStack Start re-runs its loaders.

## Publish or discard

A `scheduled` changeset must first be taken off the schedule with `cs unschedule <changeset>` before it can be published or abandoned (see [Schedule a changeset](/docs/how-to/work-a-changeset#schedule-a-changeset)), while `cs diff` and `cs preview` still work on it. Left on the schedule, it publishes when due if it still validates then; otherwise it moves to `failed`. Publish as yourself, not as the agent. If you run the command inside an agent session, prefix it with `ARONIA_AGENT=0`:

```sh
dotnet aronia cs publish <changeset>
```

The first run does not publish immediately. The prompt needs an interactive terminal, a non-agent run, and no `--json`: then it summarizes what will go live and asks you to confirm. Otherwise, such as in a script or an agent session or with `--json`, it stops and prints the exact command to re-run with `--confirm <token>`. Either way, the entire changeset publishes in one atomic transaction, so all changes go live together or none of them do.

To discard the changeset instead:

```sh
dotnet aronia cs abandon <changeset>
```

> **Warning: Abandoning deletes the changeset for good**
>
> Abandoning permanently deletes the changeset's drafts and every entry created in the changeset, whoever created them. It prompts for confirmation the same way.

## Approvals in production

In production, an agent cannot publish a changeset without human approval. That default rule applies only in production and only when an agent client initiates the publish. Instead of publishing, the agent requests a review, which gives you a link to the approval page:

```sh
dotnet aronia cs review <changeset>
```

You approve the changeset in the admin, which calls it a **request**. You confirm that it's you by [stepping up](/docs/topics/security#approvals-and-passkey-step-up) with your passkey or your provider's multi-factor sign-in. Open the link that `cs review` prints. You can also open the admin at `/admin`, choose **Today** in the panel, and find the request under **With an editor**. It isn't under **Waiting for you**, because your agent works for you, so the request counts as yours. Here is a review, shown with sample content:

> **Screenshot of the admin**
>
> 1. **What changes:** the same changes as in `cs diff`, as text or on the page.
> 2. **Your decision:** **Approve…**, or **Send back…** with a comment for more work.
> 3. **More:** the other steps. Once the request is approved, the main action is **Publish…**, with **Schedule…** beside it. Approving doesn't publish.

Each approval is bound to the exact content you reviewed. Any later edit invalidates the approval and requires a new sign-off.

You can still publish an agent's changeset directly as yourself without an approval, because the default rule checks who publishes, not who wrote the edits. To require approval for every agent-authored changeset regardless of who publishes it, set `Aronia:Approvals:AgentChangesets` to `true` in your host configuration. [Drafts and changesets](/docs/topics/changesets#isolated-changesets-for-agents) lists the other approval settings.

> **Tip: Where to go next**
>
> Read [Drafts and changesets](/docs/topics/changesets) for the full publishing model, and [The content model](/docs/topics/content-model) to see everything you can express in C#.

Source: https://getaronia.com/docs/tutorial/review-and-publish
