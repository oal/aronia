import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
import { getRequestIP } from "@tanstack/react-start/server";
import { aroniaHandler } from "@aronia-cms/tanstack-start/server";

/**
 * The server entry: the preview routes (/__aronia/preview, …/exit, …/stream), the revalidate endpoint
 * (/__aronia/revalidate, signed with ARONIA_REVALIDATE_SECRET), forms at /__aronia/form, and a page cache that a
 * publish purges by tag, around TanStack Start's own handler.
 */
const aronia = aroniaHandler({
  // What the pages may load beyond this site: their Content-Security-Policy. The browser blocks everything else and says so in its console.
  // A script from elsewhere needs its address here, and in connect too if it sends anything home. Images over https are always allowed.
  contentSecurity: {
    scripts: [], // "https://plausible.io"
    connect: [], // "https://plausible.io"
    frames: [], // "https://www.youtube-nocookie.com"
  },
  // Who may show this site in a frame, beside the site itself.
  frameAncestors: [], // "https://partner.example.com"
  // Forms editors build: POST /__aronia/form. The service token is ARONIA_FORMS_TOKEN (scope forms:submit).
  forms: {
    // The visitor's address for the form's rate limit only: the connection's, never X-Forwarded-For.
    visitorAddress: (request) => {
      try {
        return getRequestIP() ?? (request as Request & { ip?: string }).ip ?? null;
      } catch {
        return (request as Request & { ip?: string }).ip ?? null;
      }
    },
  },
});

export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
