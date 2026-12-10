import { defineTemplates } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { PageTemplate } from "./PageTemplate";

/**
 * The template for each page type. Adding a page type to the C# model makes this a type error until it has one. For a
 * `post` type, import its component and give it an entry:
 *
 *   import { PostTemplate } from "./PostTemplate";
 *
 *   post: PostTemplate,
 *
 * A template's head data is its optional static `head` (see `PageTemplate.head`), which reads that type's own fields.
 */
export const templates = defineTemplates<Schema>()({
  page: PageTemplate,
});
