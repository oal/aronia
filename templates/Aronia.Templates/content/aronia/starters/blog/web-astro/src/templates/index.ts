import { defineTemplates } from "@aronia-cms/astro";
import { shareImageOf } from "@aronia-cms/client";
import type { Schema } from "../aronia.gen";
import { presets, type pageSelect } from "../blog";
import { wordsOf } from "../words";
import CategoryTemplate from "./CategoryTemplate.astro";
import FrontPageTemplate from "./FrontPageTemplate.astro";
import PageTemplate from "./PageTemplate.astro";
import PostTemplate from "./PostTemplate.astro";
import TagTemplate from "./TagTemplate.astro";

/**
 * The template for each page type. Adding a page type to the C# model makes this a type error until it has one. `head` is
 * the page's description for search engines (its title is the entry's). `jsonLd` is what the page is about, only what it
 * shows; empty values are left out.
 */
export const templates = defineTemplates<Schema, typeof pageSelect>()({
  frontPage: { component: FrontPageTemplate, head: ({ fields }) => ({ description: fields.intro }) },
  category: { component: CategoryTemplate, head: ({ fields }) => ({ description: fields.intro }) },
  tag: { component: TagTemplate, head: (entry) => ({ description: wordsOf(entry.sys.requestedLocale).postsTagged(entry.fields.label) }) },
  page: { component: PageTemplate, head: ({ fields }) => ({ description: fields.summary }) },
  post: {
    component: PostTemplate,
    head: ({ fields }) => ({ description: fields.summary, type: "article", image: shareImageOf(fields.hero, presets.photo) }),
    jsonLd: ({ fields, sys }, { absolute }) => ({
      "@type": "BlogPosting",
      headline: fields.heading,
      description: fields.summary,
      datePublished: fields.publishedOn,
      dateModified: sys.publishedAt,
      author: { "@type": "Person", name: fields.author?.fields.name },
      image: absolute(fields.hero?.url),
      articleSection: fields.category?.sys.title,
      keywords: fields.tags.map((tag) => tag.sys.title),
    }),
  },
});
