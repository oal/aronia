// The same-origin rule for POST /__aronia/form (docs/spec/14-forms.md#address-and-origin), the same as
// Aronia.Razor.PreviewRules.IsSameOriginPost. The cases are tests/fixtures/forms/origin.json.

import { isLocalPath } from "./path.js";

/** Reads one request header, case-insensitively; null or undefined when it isn't sent. */
export type HeaderLookup = (name: string) => string | null | undefined;

/** The site's own public origins, for a server whose request URL is an internal address behind a proxy. */
export interface SameOriginOptions {
  /**
   * The site's public origins (`https://www.example.com`), from the site's configuration, never from a request
   * header. `X-Forwarded-Host` is not trusted: a proxy that changes the host must either give the request its
   * public URL or list that origin here.
   */
  publicOrigins?: readonly string[];
}

function lookup(headers: Headers | HeaderLookup): HeaderLookup {
  return typeof headers === "function" ? headers : (name) => headers.get(name);
}

/** An http(s) origin as a browser serializes it (`https://www.example.com`), or null for anything else. */
export function sameOriginOf(value: string): string | null {
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return null;
  }
  if (url.protocol !== "http:" && url.protocol !== "https:") return null;
  if (url.username !== "" || url.password !== "" || url.pathname !== "/" || url.search !== "" || url.hash !== "") return null;
  return url.origin;
}

/**
 * Whether a post comes from the site itself: a sent `Sec-Fetch-Site` must be `same-origin`; else a sent `Origin`
 * must name the request's own origin (scheme, host and port), or one of the configured public origins; with neither
 * it is a non-browser client and allowed.
 */
export function isSameOriginPost(url: URL | string, headers: Headers | HeaderLookup, options: SameOriginOptions = {}): boolean {
  const target = typeof url === "string" ? new URL(url) : url;
  const header = lookup(headers);
  const site = header("Sec-Fetch-Site");
  if (site !== null && site !== undefined) return site === "same-origin";
  const origin = header("Origin");
  if (origin === null || origin === undefined) return true;
  let from: URL;
  try {
    from = new URL(origin);
  } catch {
    return false;
  }
  if (from.protocol !== "http:" && from.protocol !== "https:") return false;
  if (from.origin === target.origin) return true;
  return (options.publicOrigins ?? []).some((value) => sameOriginOf(value) === from.origin);
}

/** A same-origin path (else `/`) with one query parameter set and any it had by that name removed. */
export function withParameter(path: string, name: string, value: string): string {
  const target = isLocalPath(path) ? path : "/";
  const hash = target.indexOf("#");
  const fragment = hash < 0 ? "" : target.slice(hash);
  const rest = hash < 0 ? target : target.slice(0, hash);
  const mark = rest.indexOf("?");
  const kept = mark < 0
    ? []
    : rest.slice(mark + 1).split("&").filter((part) => part.length > 0 && part !== name && !part.startsWith(`${name}=`));
  const base = mark < 0 ? rest : rest.slice(0, mark);
  return `${base}?${[...kept, `${name}=${encodeURIComponent(value)}`].join("&")}${fragment}`;
}
