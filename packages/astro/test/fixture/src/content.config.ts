import { defineCollection } from "astro:content";
import { createClient } from "@aronia-cms/client";
import { aroniaLoader } from "../../../dist/loader.js";
import { schema, type Schema } from "./model.js";

/** What resolving a page reads in the store and on demand alike. */
const pageSelect = { "*": true, author: { name: true } } as const;

const cms = createClient<Schema>({ baseUrl: process.env["ARONIA_URL"] ?? "http://localhost:5180", site: "main", schema });

export const collections = { pages: defineCollection({ loader: aroniaLoader({ client: cms, select: pageSelect }) }) };
