import { createClient, createTagCache } from "@aronia-cms/client";
import { aroniaMiddleware } from "../../../src/index.js";

// The CMS's address from a setting of the site's own; the forms token comes from ARONIA_FORMS_TOKEN.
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
export const onRequest = aroniaMiddleware(cms, {
  cache: process.env["PAGE_CACHE"] === "0" ? null : createTagCache(),
  ...(process.env["ARONIA_SITE"] ? { site: process.env["ARONIA_SITE"] } : {}),
  forms: process.env["ARONIA_FORMS_SITE"] ? { site: process.env["ARONIA_FORMS_SITE"] } : {},
});
