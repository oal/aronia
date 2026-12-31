import { aronia } from "@aronia-cms/astro/integration";
import node from "@astrojs/node";
import { defineConfig } from "astro/config";

// Astro's anonymous telemetry is off for every astro command here (README.md, "Telemetry"); set the variable yourself to decide.
process.env["ASTRO_TELEMETRY_DISABLED"] ??= "1";

// The host names this build's site is public on, comma-separated (with a port when it isn't the scheme's default), e.g.
// ARONIA_ALLOWED_HOSTS="www.example.com,docs.example.org". Astro trusts the Host header (and a trusted proxy's
// X-Forwarded-Host) only for these names: this decides Astro.url, Astro's same-origin check on form posts (entering
// preview and plain form posts) and clientAddress behind a proxy. Behind a proxy that ends TLS, list the public host
// here and have the proxy send X-Forwarded-Proto: https (and X-Forwarded-Host when it changes the host): Astro's own
// origin check stays on and refuses a plain form post with no Sec-Fetch-Site when the host isn't allowed. The Aronia
// middleware picks each site by Host even without it; leave it empty rather than allowing every host, since a bare `{}`
// trusts X-Forwarded-Host from anyone and lets one visitor store another host's page behind a cache keyed on Host.
const allowedDomains = (process.env["ARONIA_ALLOWED_HOSTS"] ?? "")
  .split(",")
  .map((entry) => entry.trim())
  .filter((entry) => entry.length > 0)
  .map((entry) => {
    const scheme = /^(https?):\/\//i.exec(entry);
    const authority = scheme ? entry.slice(scheme[0].length) : entry;
    const match = /^\[([^\]]+)\](?::(\d+))?$/.exec(authority) ?? /^([^:]+)(?::(\d+))?$/.exec(authority);
    if (!match) return { hostname: authority };
    const hostname = match[1] ?? authority;
    const port = match[2];
    const protocol = scheme?.[1]?.toLowerCase();
    return {
      hostname,
      ...(protocol ? { protocol } : {}),
      ...(port !== undefined ? { port } : {}),
    };
  });

// Every page renders on demand (the catch-all resolves the path through the Query API), on Node in production
// (`npm run build && npm start`). PORT comes from Aspire or aronia dev.
export default defineConfig({
  output: "server",
  adapter: node({ mode: "standalone" }),
  integrations: [
    // The built server doesn't start without ARONIA_URL.
    aronia({
      // What the pages may load beyond this site: their Content-Security-Policy, in the built site (Astro has none under its dev server).
      // The browser blocks everything else and says so in its console. A script from elsewhere needs its address here, and in connect too
      // if it sends anything home. Images over https are always allowed. Who may show this site in a frame is in src/middleware.ts.
      contentSecurity: {
        scripts: [], // "https://plausible.io"
        connect: [], // "https://plausible.io"
        frames: [], // "https://www.youtube-nocookie.com"
      },
    }),
  ],
  server: { port: Number(process.env["PORT"] ?? 4321) },
  security: { allowedDomains },
});
