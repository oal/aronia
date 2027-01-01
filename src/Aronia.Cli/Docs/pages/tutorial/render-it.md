# Render it

Build a typed template for the new content type in TanStack Start, Astro, or Razor.

> **At a glance**
>
> Every page type maps to a typed template, resolved through a single catch-all route in headless front ends or directly by the host in Razor.
>
> - Missing templates fail at build or typecheck time until you [register a template per page type](/docs/tutorial/render-it#register-a-template-per-page-type) (`web/src/templates/index.ts` for headless, or inheriting `PageTemplate<T>` for Razor). In headless front ends, missing templates are allowed only when the registry has a `fallback`. In the generated Razor project, `ARN0034` is a warning treated as an error.
> - Mark fields with `useEditable`, `editableFor`, or `Edit(...)` when you [write the template](/docs/tutorial/render-it#write-the-template) so clicking them in the admin preview opens the field in the editor.
> - [After a publish](/docs/tutorial/render-it#after-a-publish), a headless front end with a `revalidate` webhook configured purges only the pages affected by that publish so they re-render on the next request, while Razor serves the updated content immediately.

This part renders the `post` page type you modeled. Each front end resolves the requested URL to an entry and chooses the template registered for its content type. You will register the template, write it, and open the post at `/hello`.

> **TanStack Start**
>
> The TanStack Start front end uses a single catch-all route at `web/src/routes/$.tsx`. Its loader asks the [Query API](/docs/ref/query-api) what lives at the requested URL, and the route renders the template registered for that content type:
>
> ```tsx
> export const Route = createFileRoute("/$")({
>   loader: ({ location }) => resolvePage({ data: location.pathname }),
>   component: CatchAll,
> });
>
> function CatchAll() {
>   const { page, preview } = Route.useLoaderData();
>   return (
>     <AroniaPreview session={preview}>
>       <PageTemplate<Schema> templates={templates} page={page} />
>     </AroniaPreview>
>   );
> }
> ```

> **Astro**
>
> The Astro front end uses a single catch-all route at `web/src/pages/[...path].astro`. It asks the [Query API](/docs/ref/query-api) what lives at the requested URL and renders the template registered for that content type:
>
> ```astro
> ---
> import { resolvePage } from "@aronia-cms/astro";
> const result = await resolvePage(Astro);
> if (result.kind !== "page") return result.response;   // redirect, 404, 410 gone, or members-only refusal (401/403)
> ---
> <PageTemplate templates={templates} page={result.page} />
> ```

> **Razor**
>
> With Razor, you don't write any routes. For every request, the host resolves the URL and renders the matching `PageTemplate<T>` component through the `<PageView>` in `App.razor`, inside the layout the template names or, by default, `MainLayout` in `Example.Cms/Layouts/`. [Render a site with Razor](/docs/how-to/razor-front-end) covers routes and templates in full.

## Register a template per page type

Templates are mapped to page types in `web/src/templates/index.ts`. `aronia dev` regenerates `web/src/aronia.gen.ts` automatically; otherwise run `dotnet aronia codegen`. Once regenerated, adding a page type to the C# model makes TypeScript fail compilation until you provide a template for it or add a `fallback`. Run typecheck to see the error:

```sh
cd web && npm run typecheck
```

Now add `post` to the registry.

> **TanStack Start**
>
> ```ts
> import { PostTemplate } from "./PostTemplate";
>
> export const templates = defineTemplates<Schema>()({
>   page: PageTemplate,
>   post: PostTemplate,
> });
> ```

> **Astro**
>
> ```ts
> import PostTemplate from "./PostTemplate.astro";
>
> export const templates = defineTemplates<Schema>()({
>   page: { component: PageTemplate, head: (entry) => ({ description: entry.fields.summary }) },
>   post: { component: PostTemplate },
> });
> ```

> **Razor**
>
> You already registered the template in the previous part by inheriting `PageTemplate<BlogPost>`. The `ARN0034` warning (a build failure in this project, which treats warnings as errors) catches page types without a `PageTemplate<T>`, just as TypeScript's typecheck does for headless front ends.

## Write the template

In a headless front end, `entry.fields` is fully typed from your C# model. A `DateOnly` arrives as an ISO date string, rich text arrives as a typed document, and references arrive as stubs carrying `sys.title` and `sys.url` (either may be `null`). In Razor, `Entry` is your C# record itself: `Entry.PublishedOn` is a `DateOnly` and `Entry.Body` is `RichText`, with no codegen step.

To make clicking a field in the admin's preview open it in the editor, [mark it as editable](/docs/how-to/set-up-preview#mark-what-an-editor-can-click).

> **TanStack Start**
>
> `useEditable` marks fields. Save the template at `web/src/templates/PostTemplate.tsx`:
>
> ```tsx
> import { RichText, useEditable, type TemplateProps } from "@aronia-cms/tanstack-start";
> import type { Schema } from "../aronia.gen";
>
> export function PostTemplate({ entry }: TemplateProps<Schema, "post">) {
>   const { heading, publishedOn, body } = entry.fields;
>   const editable = useEditable();
>   return (
>     <article>
>       <h1 {...editable(entry, "heading")}>{heading}</h1>
>       <time dateTime={publishedOn}>{publishedOn}</time>
>       <RichText value={body} className="body" />
>     </article>
>   );
> }
> ```
>
> Open `http://localhost:5181/hello` to see your post rendered, then run `npm run typecheck` again. It now passes.

> **Astro**
>
> Pass `Astro.locals.aronia.preview` to `editableFor`. Save the template at `web/src/templates/PostTemplate.astro`:
>
> ```astro
> ---
> import { editableFor, type TemplateProps } from "@aronia-cms/astro";
> import RichText from "@aronia-cms/astro/RichText.astro";
> import type { Schema } from "../aronia.gen";
>
> type Props = TemplateProps<Schema, "post">;
> const { entry } = Astro.props;
> const editable = editableFor(Astro.locals.aronia.preview);
> ---
> <article>
>   <h1 {...editable(entry, "heading")}>{entry.fields.heading}</h1>
>   <time datetime={entry.fields.publishedOn}>{entry.fields.publishedOn}</time>
>   <RichText value={entry.fields.body} />
> </article>
> ```
>
> Open `http://localhost:5181/hello` to see your post rendered, then run `npm run typecheck` again.

> **Razor**
>
> `Edit(...)` marks a field. Replace the stub in `Example.Cms/Templates/PostTemplate.razor`:
>
> ```razor
> @using System.Globalization
> @inherits PageTemplate<BlogPost>
>
> <PageHead />
> <article>
>     <h1 @attributes="Edit(p => p.Heading)">@Entry.Heading</h1>
>     <time datetime="@Entry.PublishedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)">@Entry.PublishedOn.ToString("d MMMM yyyy", CultureInfo.CurrentCulture)</time>
>     <RichTextView Value="Entry.Body" Field="@nameof(Entry.Body)" Class="body" />
> </article>
> ```
>
> The title comes from the default head `PageView` renders (or pass `Title=`); a template's own `<PageHead />` only adds or changes description, SEO tags, and other head content. Open `http://localhost:5180/hello` to see your post rendered.

## List related entries

> **Razor**
>
> A template reads other entries through `Site`, the reader for the request. List the latest posts at the bottom of each post:
>
> ```razor
> <section>
>     <h2>Latest posts</h2>
>     @foreach (var post in _latest)
>     {
>         <p><a href="@UrlOf(post)">@post.Entry.Heading</a></p>
>     }
> </section>
>
> @code {
>     private IReadOnlyList<EntryRead<BlogPost>> _latest = [];
>
>     protected override async Task OnInitializedAsync()
>     {
>         _latest = await Site.Query<BlogPost>()
>             .OrderByDescending(p => p.PublishedOn)
>             .Take(5)
>             .ToListAsync();
>     }
> }
> ```
>
> `Site.Query<BlogPost>()` reads posts as the visitor sees them. In preview, that is the draft stack instead of only published posts, and the page's cache tags include what it read, so publishing a post purges the pages that list it. The [Razor reference](/docs/ref/razor#typed-queries) covers filters, projections, and search on the same reader.

## After a publish

> **TanStack Start and Astro**
>
> In `aronia dev`, the default page cache is off, so every request renders the page again. In production, once `ARONIA_REVALIDATE_SECRET` is set and a [`revalidate` webhook](/docs/how-to/receive-webhooks#receive-revalidation-deliveries) is registered, a publish purges only the pages affected by that publish, and purged pages re-render on their next request. [Caching](/docs/topics/caching) explains how that works.

> **Razor**
>
> The host renders each page directly from published content on request, so published changes appear immediately with no separate front end to notify.

Next, you will [have a coding agent revise the post](/docs/tutorial/let-an-agent-draft).

Source: https://getaronia.com/docs/tutorial/render-it
