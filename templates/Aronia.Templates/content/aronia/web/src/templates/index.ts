import { defineTemplates } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { PageTemplate } from "./PageTemplate";

/** The template for each page type. Adding a page type to the C# model makes this a type error until it has one. */
export const templates = defineTemplates<Schema>()({
  page: PageTemplate,
});
