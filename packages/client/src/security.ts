// The headers that say what a page may load and who may frame it (docs/spec/09-security.md#a-sites-pages). The rule is
// written in C# too (src/Aronia.Razor/SiteHeaders.cs); both run tests/fixtures/security/cases.json.

/**
 * What a site's pages may load beyond the site itself, each a list of CSP sources: an origin (`https://plausible.io`), a
 * scheme (`https:`) or, for an inline script, its hash (`'sha256-…'`). Nothing has to be listed for what Aronia's packages add.
 */
export interface ContentSecurity {
  /** Scripts. One that sends something home often needs its origin in `connect` too. */
  readonly scripts?: readonly string[];
  readonly styles?: readonly string[];
  /** Images, beside the site's own, `data:` and anything over https. */
  readonly images?: readonly string[];
  /** Video and audio, beside the site's own and anything over https. */
  readonly media?: readonly string[];
  readonly fonts?: readonly string[];
  /** What scripts may fetch, or open a socket to. */
  readonly connect?: readonly string[];
  /** Pages shown in an `<iframe>`: a video player, a map. */
  readonly frames?: readonly string[];
  /** Where forms may be sent. */
  readonly forms?: readonly string[];
}

export interface PolicyOptions {
  /** The hashes of the page's own inline scripts (`sha256-…`). */
  readonly scriptHashes?: readonly string[];
  /** For a dev server: inline and evaluated scripts, sockets, and images over plain http too, as hot reload needs. Default false. */
  readonly development?: boolean;
}

/** A policy's directives by name, in the order they are written, without `frame-ancestors` (`secureHeaders` adds it). */
export function policyDirectives(allow: ContentSecurity = {}, options: PolicyOptions = {}): [name: string, sources: string[]][] {
  const { scriptHashes = [], development = false } = options;
  const scripts = [...scriptHashes.map((hash) => `'${hash}'`), ...checked(allow.scripts)];
  return [
    ["default-src", ["'self'"]],
    // A hash or a nonce turns 'unsafe-inline' off, so development has none.
    ["script-src", development ? ["'self'", "'unsafe-inline'", "'unsafe-eval'", ...scripts.filter((s) => !/^'(?:sha|nonce-)/.test(s))] : ["'self'", ...scripts]],
    // Inline styles stay allowed: a focal point is a style attribute, and the preview's overlay brings a style element.
    ["style-src", ["'self'", "'unsafe-inline'", ...checked(allow.styles)]],
    // Which address the CMS serves images on is the CMS's to say, and isn't known here.
    ["img-src", ["'self'", "data:", "https:", ...(development ? ["http:"] : []), ...checked(allow.images)]],
    ["media-src", ["'self'", "https:", ...(development ? ["http:"] : []), ...checked(allow.media)]],
    ["font-src", ["'self'", "data:", ...checked(allow.fonts)]],
    ["connect-src", ["'self'", ...(development ? ["ws:", "wss:"] : []), ...checked(allow.connect)]],
    ["frame-src", ["'self'", ...checked(allow.frames)]],
    ...(development ? [["worker-src", ["'self'", "blob:"]] as [string, string[]]] : []),
    ["object-src", ["'none'"]],
    ["base-uri", ["'self'"]],
    ["form-action", ["'self'", ...checked(allow.forms)]],
  ];
}

/** `policyDirectives` as a header's text. */
export function contentSecurityPolicy(allow: ContentSecurity = {}, options: PolicyOptions = {}): string {
  return policyDirectives(allow, options).map(([name, sources]) => `${name} ${sources.join(" ")}`).join("; ");
}

/**
 * A source with a space, a comma or a semicolon would be read as something else, `'none'` as nothing beside the site itself, and a
 * header can't carry what isn't ASCII, so they are refused when the app starts.
 */
function checked(sources: readonly string[] = []): readonly string[] {
  for (const source of sources) {
    if (!/^(?!'none'$)(?:(?![;,])[!-~])+$/i.test(source)) throw new TypeError(`"${source}" isn't one source of a Content-Security-Policy: list each on its own, such as "https://example.com", with a host name's other letters than a-z in its xn-- form.`);
  }
  return sources;
}

/** The adapters' `frameAncestors`, refused like any other source when one isn't one. */
export function checkedFrameAncestors(sources?: readonly string[]): readonly string[] {
  return checked(sources);
}

/** What `secureHeaders` needs to know of an answer. */
export interface SecureHeadersOptions {
  /** The page's policy; without one only who may frame it is said. */
  readonly policy?: string | null;
  /** Who may frame the page beside the site itself (the adapters' `frameAncestors`), checked with `checkedFrameAncestors`. */
  readonly frameAncestors?: readonly string[];
  /** The admin's origin when the page is in its preview pane, and the CMS confirmed it (`PreviewSession.adminOrigin`). */
  readonly adminOrigin?: string | null;
}

/**
 * Puts the protective headers on an answer: `X-Content-Type-Options: nosniff`, a `Referrer-Policy`, and on a page a
 * `Content-Security-Policy` whose `frame-ancestors` lets in the site itself, who else the app allows and, in its preview pane, the
 * admin. A header the app set stays: its own policy only gets `frame-ancestors`, when it has none.
 */
export function secureHeaders(headers: Headers, options: SecureHeadersOptions = {}): void {
  if (!headers.has("X-Content-Type-Options")) headers.set("X-Content-Type-Options", "nosniff");
  if (!headers.has("Referrer-Policy")) headers.set("Referrer-Policy", "strict-origin-when-cross-origin");
  if (!/^text\/html\b/i.test(headers.get("Content-Type") ?? "")) return;
  const admin = options.adminOrigin ?? null;
  const own = headers.get("Content-Security-Policy") ?? options.policy ?? "";
  if (!/(?:^|[;,])\s*frame-ancestors(?:\s|[;,]|$)/i.test(own)) {
    const others = [...(options.frameAncestors ?? []), ...(admin === null ? [] : [admin])];
    const ancestors = ["frame-ancestors 'self'", ...others].join(" ");
    headers.set("Content-Security-Policy", own.trim() === "" ? ancestors : `${own.replace(/[;\s]+$/, "")}; ${ancestors}`);
    // It can't name another origin, and would keep them out in browsers that read it.
    if (others.length > 0) headers.delete("X-Frame-Options");
  }
  // Nor when the app's own frame-ancestors names the admin.
  if (admin !== null) headers.delete("X-Frame-Options");
}

/**
 * The CMS's origin for `img-src`, when both it and the page are on this machine: a production build tried out locally
 * shows its images over plain http. Null anywhere else, where the CMS's address stays the server's.
 */
export function localImages(pageUrl: string | URL, cmsUrl: string): string | null {
  try {
    const cms = new URL(cmsUrl);
    return cms.protocol === "http:" && isLoopback(cms.hostname) && isLoopback(new URL(pageUrl).hostname) ? cms.origin : null;
  } catch {
    return null;
  }
}

function isLoopback(hostname: string): boolean {
  return hostname === "localhost" || hostname.endsWith(".localhost") || hostname === "[::1]" || /^127(?:\.\d{1,3}){3}$/.test(hostname);
}

/** A policy with another source for images and media. */
export function withImagesFrom(policy: string, origin: string): string {
  return policy.replace(/(^|;\s*)(img-src|media-src)(?=\s)/g, `$1$2 ${origin}`);
}
