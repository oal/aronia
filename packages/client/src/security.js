// The headers that say what a page may load and who may frame it (docs/spec/09-security.md#a-sites-pages). The rule is
// written in C# too (src/Aronia.Razor/SiteHeaders.cs); both run tests/fixtures/security/cases.json.
/** A policy's directives by name, in the order they are written, without `frame-ancestors` (`secureHeaders` adds it). */
export function policyDirectives(allow = {}, options = {}) {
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
        ...(development ? [["worker-src", ["'self'", "blob:"]]] : []),
        ["object-src", ["'none'"]],
        ["base-uri", ["'self'"]],
        ["form-action", ["'self'", ...checked(allow.forms)]],
    ];
}
/** `policyDirectives` as a header's text. */
export function contentSecurityPolicy(allow = {}, options = {}) {
    return policyDirectives(allow, options).map(([name, sources]) => `${name} ${sources.join(" ")}`).join("; ");
}
/**
 * A source with a space, a comma or a semicolon would be read as something else, `'none'` as nothing beside the site itself, and a
 * header can't carry what isn't ASCII, so they are refused when the app starts.
 */
function checked(sources = []) {
    for (const source of sources) {
        if (!/^(?!'none'$)(?:(?![;,])[!-~])+$/i.test(source))
            throw new TypeError(`"${source}" isn't one source of a Content-Security-Policy: list each on its own, such as "https://example.com", with a host name's other letters than a-z in its xn-- form.`);
    }
    return sources;
}
/** The adapters' `frameAncestors`, refused like any other source when one isn't one. */
export function checkedFrameAncestors(sources) {
    return checked(sources);
}
/**
 * Puts the protective headers on an answer: `X-Content-Type-Options: nosniff`, a `Referrer-Policy`, and on a page a
 * `Content-Security-Policy` whose `frame-ancestors` lets in the site itself, who else the app allows and, in its preview pane, the
 * admin. A header the app set stays: its own policy only gets `frame-ancestors`, when it has none.
 */
export function secureHeaders(headers, options = {}) {
    if (!headers.has("X-Content-Type-Options"))
        headers.set("X-Content-Type-Options", "nosniff");
    if (!headers.has("Referrer-Policy"))
        headers.set("Referrer-Policy", "strict-origin-when-cross-origin");
    if (!/^text\/html\b/i.test(headers.get("Content-Type") ?? ""))
        return;
    const admin = options.adminOrigin ?? null;
    const own = headers.get("Content-Security-Policy") ?? options.policy ?? "";
    if (!/(?:^|[;,])\s*frame-ancestors(?:\s|[;,]|$)/i.test(own)) {
        const others = [...(options.frameAncestors ?? []), ...(admin === null ? [] : [admin])];
        const ancestors = ["frame-ancestors 'self'", ...others].join(" ");
        headers.set("Content-Security-Policy", own.trim() === "" ? ancestors : `${own.replace(/[;\s]+$/, "")}; ${ancestors}`);
        // It can't name another origin, and would keep them out in browsers that read it.
        if (others.length > 0)
            headers.delete("X-Frame-Options");
    }
    // Nor when the app's own frame-ancestors names the admin.
    if (admin !== null)
        headers.delete("X-Frame-Options");
}
/**
 * The CMS's origin for `img-src`, when both it and the page are on this machine: a production build tried out locally
 * shows its images over plain http. Null anywhere else, where the CMS's address stays the server's.
 */
export function localImages(pageUrl, cmsUrl) {
    try {
        const cms = new URL(cmsUrl);
        return cms.protocol === "http:" && isLoopback(cms.hostname) && isLoopback(new URL(pageUrl).hostname) ? cms.origin : null;
    }
    catch {
        return null;
    }
}
function isLoopback(hostname) {
    return hostname === "localhost" || hostname.endsWith(".localhost") || hostname === "[::1]" || /^127(?:\.\d{1,3}){3}$/.test(hostname);
}
/** A policy with another source for images and media. */
export function withImagesFrom(policy, origin) {
    return policy.replace(/(^|;\s*)(img-src|media-src)(?=\s)/g, `$1$2 ${origin}`);
}
//# sourceMappingURL=security.js.map