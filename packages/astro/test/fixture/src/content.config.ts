import { defineCollection } from "astro:content";
import { createClient } from "@aronia-cms/client";
import { aroniaLoader } from "../../../dist/loader.js";

const cms = createClient({ baseUrl: process.env["ARONIA_URL"] ?? "http://localhost:5180", site: "main" });

export const collections = { pages: defineCollection({ loader: aroniaLoader({ client: cms }) }) };
