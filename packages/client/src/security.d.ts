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
export declare function policyDirectives(allow?: ContentSecurity, options?: PolicyOptions): [name: string, sources: string[]][];
/** `policyDirectives` as a header's text. */
export declare function contentSecurityPolicy(allow?: ContentSecurity, options?: PolicyOptions): string;
/** The adapters' `frameAncestors`, refused like any other source when one isn't one. */
export declare function checkedFrameAncestors(sources?: readonly string[]): readonly string[];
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
export declare function secureHeaders(headers: Headers, options?: SecureHeadersOptions): void;
/**
 * The CMS's origin for `img-src`, when both it and the page are on this machine: a production build tried out locally
 * shows its images over plain http. Null anywhere else, where the CMS's address stays the server's.
 */
export declare function localImages(pageUrl: string | URL, cmsUrl: string): string | null;
/** A policy with another source for images and media. */
export declare function withImagesFrom(policy: string, origin: string): string;
