import { createClient, createTagCache } from "@aronia-cms/client";
import type { MiddlewareHandler } from "astro";
import { sequence } from "astro:middleware";
import { aroniaMiddleware } from "../../../src/index.js";

const schema = {
  hash: "sha256:forms-fixture",
  sites: { main: { locales: ["en"], defaultLocale: "en" } },
  types: {
    landingPage: {
      kind: "page",
      fields: {
        heading: { kind: "text" },
        form: { kind: "ref", targets: ["form"] },
      },
    },
  },
} as const;
const cms = createClient({ baseUrl: process.env["CMS_ADDRESS"]!, site: "main", schema: schema as never });

// Runs before the Aronia middleware in a sequence: a posted page drawn again must run it too.
const before: MiddlewareHandler = async (context, next) => {
  (context.locals as { ownPath?: string }).ownPath = context.url.pathname;
  return next();
};

export const onRequest = sequence(before, aroniaMiddleware(cms, {
  cache: process.env["PAGE_CACHE"] === "0" ? null : createTagCache(),
  ...(process.env["ARONIA_SITE"] ? { site: process.env["ARONIA_SITE"] } : {}),
  forms: process.env["ARONIA_FORMS_SITE"] ? { site: process.env["ARONIA_FORMS_SITE"] } : {},
}));
