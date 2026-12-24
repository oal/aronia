// The integration for astro.config.mjs: what belongs to the build rather than to a request. The pages' policy, which Astro
// sends and to which it adds the scripts it wrote into the page, by hash (docs/spec/09-security.md#a-sites-pages); the middleware adds who
// may frame the page. And the built server's check that it was told where its CMS is.

import type { AstroIntegration, AstroUserConfig } from "astro";
import { ARONIA_URL_MISSING, policyDirectives, type ContentSecurity } from "@aronia-cms/client";

export type { ContentSecurity } from "@aronia-cms/client";

type Csp = Exclude<NonNullable<NonNullable<AstroUserConfig["security"]>["csp"]>, boolean> & { algorithm: "SHA-256" };

export interface AroniaIntegrationOptions {
  /**
   * What pages may load beyond the site itself, sent as their `Content-Security-Policy`: `{ scripts: ["https://plausible.io"] }`,
   * or `{}` for nothing more. Astro has no policy under its dev server. Left out, pages say who may frame them and nothing
   * about what they load. Who may frame them is the middleware's `frameAncestors`.
   * Astro writes this policy over one that a page sets with `Astro.response.headers`. A page adds to it in its own frontmatter,
   * `Astro.csp?.insertDirective("frame-ancestors 'none'")`; an endpoint's `Response`, or a middleware after `aroniaMiddleware` in a
   * `sequence`, sets a policy of its own, which wins.
   */
  contentSecurity?: ContentSecurity;
  /** Whether the built server refuses to start without `ARONIA_URL`. Default true; `false` for a site that gives its client the CMS's address another way. */
  requireUrl?: boolean;
}

const MISSING = `${ARONIA_URL_MISSING} A site that gives its client the address another way sets requireUrl: false on aronia() in astro.config.mjs.`;

/** `integrations: [aronia({ contentSecurity: {} })]`. */
export function aronia(options: AroniaIntegrationOptions = {}): AstroIntegration {
  return {
    name: "@aronia-cms/astro",
    hooks: {
      "astro:config:setup": ({ updateConfig }) => {
        updateConfig({
          ...(options.contentSecurity ? { security: { csp: cspOf(options.contentSecurity) } } : {}),
          ...(options.requireUrl === false ? {} : { vite: { plugins: [requireUrl()] } }),
        });
      },
    },
  };
}

function cspOf(allow: ContentSecurity): Csp {
  const directives = policyDirectives(allow);
  const of = (name: string) => directives.find(([n]) => n === name)?.[1] ?? [];
  const scripts = of("script-src");
  const isHash = (source: string) => /^'sha(?:256|384|512)-/.test(source);
  return {
    algorithm: "SHA-256",
    directives: directives.filter(([name]) => name !== "script-src" && name !== "style-src").map(([name, sources]) => `${name} ${sources.join(" ")}`) as NonNullable<Csp["directives"]>,
    scriptDirective: {
      resources: scripts.filter((s) => !isHash(s)),
      hashes: scripts.filter(isHash).map((s) => s.slice(1, -1)) as NonNullable<NonNullable<Csp["scriptDirective"]>["hashes"]>,
    },
    // With 'unsafe-inline' among them, Astro lists no hashes, which would turn it off.
    styleDirective: { resources: of("style-src"), hashes: [] },
  };
}

/**
 * Astro loads the site's modules at the first request, so what they need is asked for where the server starts: first in the
 * built server's entry. A static build has none, and reads the CMS while it builds.
 */
function requireUrl() {
  const check = `if (globalThis.process && !process.env.ARONIA_URL) { console.error(${JSON.stringify(MISSING)}); process.exit(1); }\n`;
  return {
    name: "@aronia-cms/astro:require-url",
    apply: "build" as const,
    applyToEnvironment: (environment: { name: string }) => environment.name === "ssr",
    renderChunk: (code: string, chunk: { isEntry: boolean; fileName: string }) => (chunk.isEntry && /^entry\.m?js$/.test(chunk.fileName) ? { code: check + code, map: null } : null),
  };
}
