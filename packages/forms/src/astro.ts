// Helpers for the Astro components (docs/spec/14-forms.md): the rich text of a form input as HTML, and the
// framework-free context that the components share with the React entry.

import { toHtml, type RichText } from "@aronia-cms/richtext";
import { isLocalPath } from "./path.js";

/** The HTML of a rich text input's document, or null when there is nothing to draw. */
export function richTextHtml(text: unknown): string | null {
  if (text === null || text === undefined || typeof text !== "object") return null;
  const doc = text as { type?: unknown; content?: unknown };
  if (doc.type !== "doc" || !Array.isArray(doc.content)) return null;
  const html = toHtml(text as RichText);
  return html.length === 0 ? null : html;
}

/**
 * After a plain form post, the browser's address is still the form's endpoint (`/__aronia/form`),
 * while the answer is the posted page drawn again with 422, 429 or 503. When that is what the
 * document shows, put the posted page's own address back, so a link or reload goes to the page.
 */
export function atPostedPage(): void {
  if (typeof document === "undefined") return;
  // The posted form is the one with the errors or the notice: another form on the page may name another page.
  const form = document.querySelector(".aronia-form-errors, .aronia-form-notice")?.closest<HTMLFormElement>("form[data-aronia-form]")
    ?? document.querySelector<HTMLFormElement>("form[data-aronia-form]");
  if (form === null) return;
  const endpoint = form.getAttribute("action") || form.dataset["aroniaEndpoint"] || "/__aronia/form";
  let endpointPath: string;
  try {
    endpointPath = new URL(endpoint, document.location.href).pathname;
  } catch {
    return;
  }
  if (document.location.pathname !== endpointPath) return;
  const page = form.querySelector<HTMLInputElement>('input[name="page"]')?.value;
  if (page === undefined || !isLocalPath(page)) return;
  globalThis.history.replaceState(null, "", page);
}
