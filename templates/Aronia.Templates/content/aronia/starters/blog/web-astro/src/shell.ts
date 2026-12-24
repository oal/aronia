import { defineShell } from "@aronia-cms/astro";
import type { Schema } from "./aronia.gen";

/** What is around every page, read beside it: the site's tree (the front page names the blog, its children are the menu). */
export const shell = defineShell<Schema>()(({ q }) => ({
  front: q.tree({ depth: 1, limit: 100, select: { sys: true } }),
}));
