// The same-origin rule for POST /__aronia/form (docs/spec/14-forms.md#address-and-origin), the same as
// Aronia.Razor.PreviewRules.IsSameOriginPost. The cases are tests/fixtures/forms/origin.json.

import { isLocalPath } from "./path.js";

/** Reads one request header, case-insensitively; null or undefined when it isn't sent. */
export type HeaderLookup = (name: string) => string | null | undefined;

function lookup(headers: Headers | HeaderLookup): HeaderLookup {
  return typeof headers === "function" ? headers : (name) => headers.get(name);
}

/**
 * Whether a post comes from the site itself: a sent `Sec-Fetch-Site` must be `same-origin`; else a sent `Origin`
 * must name the request's host or the first `X-Forwarded-Host`; with neither it is a non-browser client and allowed.
 */
export function isSameOriginPost(url: URL | string, headers: Headers | HeaderLookup): boolean {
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
  const forwarded = header("X-Forwarded-Host")?.split(",")[0]?.trim();
  return from.host === target.host || (forwarded !== undefined && from.host === forwarded);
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
