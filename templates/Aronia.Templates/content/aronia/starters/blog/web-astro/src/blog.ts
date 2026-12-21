import type { TemplateProps } from "@aronia-cms/astro";
import { presetsOf, type Selected } from "@aronia-cms/client";
import { schema, type Schema } from "./aronia.gen";

// What the pages share. The blog has one locale; with more, pass `locale` to each read (client.entries, tree, search).

/** What resolving a page reads: all its fields, and a post's author whole, for the bio. Other references have their title and URL without it. */
export const pageSelect = { "*": true, "...post": { author: { name: true, bio: true } } } as const;

/** What a template gets for a page type: its entry, as `pageSelect` reads it. */
export type PageProps<K extends Schema["pageTypes"]> = TemplateProps<Schema, K, typeof pageSelect>;

/** What a card in a list shows of a post. */
export const cardSelect = { heading: true, summary: true, hero: true, publishedOn: true, category: true } as const;

export type PostCard = Selected<Schema, "post", typeof cardSelect>;

/** The model's presets by name: the photo crop, in the sizes browsers want. */
export const presets = presetsOf(schema);
