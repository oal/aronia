import { defineTemplates } from "@aronia-cms/astro";
import type { Schema } from "../aronia.gen";
import PageTemplate from "./PageTemplate.astro";

/** The template for each page type. Adding a page type to the C# model makes this a type error until it has one. */
export const templates = defineTemplates<Schema>()({
  page: { component: PageTemplate, head: (entry) => ({ description: entry.fields.summary }) },
});
