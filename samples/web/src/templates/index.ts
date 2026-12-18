import { defineTemplates } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { ArticlePage } from "./ArticlePage";
import { DocPage } from "./DocPage";
import { LandingPage } from "./LandingPage";
import { NewsPage } from "./NewsPage";

/** The template for each page type. Adding a page type to the C# model makes this a type error until it has one. */
export const templates = defineTemplates<Schema>()({
  article: ArticlePage,
  docPage: DocPage,
  landingPage: LandingPage,
  newsPage: NewsPage,
});
