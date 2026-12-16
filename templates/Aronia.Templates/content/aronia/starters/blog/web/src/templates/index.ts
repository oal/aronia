import { defineTemplates } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { CategoryTemplate } from "./CategoryTemplate";
import { FrontPageTemplate } from "./FrontPageTemplate";
import { PageTemplate } from "./PageTemplate";
import { PostTemplate } from "./PostTemplate";
import { TagTemplate } from "./TagTemplate";

/** The template of each page type. Adding a page type to the C# model makes this a type error until it has one. */
export const templates = defineTemplates<Schema>()({
  frontPage: FrontPageTemplate,
  category: CategoryTemplate,
  post: PostTemplate,
  tag: TagTemplate,
  page: PageTemplate,
});
