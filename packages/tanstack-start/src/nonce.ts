// How the router's inline scripts are told from any others (docs/spec/09-security.md#a-sites-pages). While a page renders,
// the handler gives them a nonce nobody can guess, through `routerNonce()` in the app's router. Then it takes every nonce
// out and lists the scripts that had one by hash, so the page and its header stay the same for everyone who gets it from a
// cache. A script that came into the page any other way has no nonce, so no hash, and doesn't run.

const KEY = Symbol.for("aronia.scriptNonce");

type Holder = { [KEY]?: () => string | undefined };

/** Says where the render's nonce is read (the server half does, once). On `globalThis`, since a bundle may hold this module twice. */
export function provideNonce(read: () => string | undefined): void {
  (globalThis as Holder)[KEY] = read;
}

/**
 * The router's `ssr` option (`createRouter({ routeTree, ssr: routerNonce() })`), which a handler with `contentSecurity` needs: the
 * nonce of the page being rendered. Empty in the browser, and without that option.
 */
export function routerNonce(): { nonce?: string } {
  const nonce = (globalThis as Holder)[KEY]?.();
  return nonce === undefined ? {} : { nonce };
}

/** The page without its nonces, and the hashes of the inline scripts that had one. */
export async function hashScripts(html: string, nonce: string): Promise<{ html: string; hashes: string[] }> {
  const texts = new Set<string>();
  const attribute = ` nonce="${nonce}"`;
  const scripts = /<script\b((?:"[^"]*"|'[^']*'|[^'">])*)>([\s\S]*?)<\/script\b/gi;
  for (const [, attributes = "", text = ""] of html.matchAll(scripts)) {
    // A `<` in the tag means that an unclosed quote before it took this script's nonce, as browsers check too.
    if (text !== "" && attributes.includes(attribute) && !attributes.includes("<") && !/\ssrc\s*=/i.test(attributes)) texts.add(text.replace(/\r\n?/g, "\n"));
  }
  const hashes: string[] = [];
  for (const text of texts) {
    let binary = "";
    for (const byte of new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text)))) binary += String.fromCharCode(byte);
    hashes.push(`sha256-${btoa(binary)}`);
  }
  // The router says it once more in a meta element, which the browser's router would put on scripts it adds.
  return { html: html.replaceAll(new RegExp(`<meta[^<>]*content="${nonce}"[^<>]*>`, "g"), "").replaceAll(attribute, ""), hashes };
}
