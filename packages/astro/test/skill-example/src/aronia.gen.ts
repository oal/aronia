// A small fixture schema for the agent skill's Astro example (the real types come from aronia codegen).
import type { Component, Entry } from "@aronia-cms/client";

export type Hero = Component<"hero", { headline: string }>;
export type Quote = Component<"quote", { text: string }>;
export type Article = Entry<"article", { heading: string; sections: (Hero | Quote)[] }, Locale>;
export type Menu = Entry<"menu", { key: string }, Locale>;
export type SiteSettings = Entry<"siteSettings", { title: string }, Locale>;
export type Locale = "en";

export interface Schema {
  types: { article: Article; menu: Menu; siteSettings: SiteSettings };
  pageTypes: "article";
  sites: { main: { locales: "en" } };
  singletons: { menu: true; siteSettings: false };
}
