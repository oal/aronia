import { defineTemplates } from "@aronia-cms/astro";
import type { Schema } from "../aronia.gen";
import PageTemplate from "./PageTemplate.astro";

/**
 * The template for each page type. Adding a page type to the C# model makes this a type error until it has one. For a
 * `post` type, import its component and give it an entry:
 *
 *   import PostTemplate from "./PostTemplate.astro";
 *
 *   post: { component: PostTemplate },
 *
 * `head` is optional and reads that type's own fields: copy `page`'s only if the type has a `summary` too.
 */
export const templates = defineTemplates<Schema>()({
  page: { component: PageTemplate, head: (entry) => ({ description: entry.fields.summary }) },
});
