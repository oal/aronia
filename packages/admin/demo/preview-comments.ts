// Comments on the demonstration's preview page (public/preview/article.js), by the overlay's own code for them: the marks, the markers and
// what the person selects, as a site's page has them. Built beside the page as preview/comments.js (vite.config.ts).
import { PageComments } from "../node_modules/@aronia-cms/preview/dist/comments.js";
import { PREVIEW_PROTOCOL_VERSION, readBrowse, readComments } from "@aronia-cms/preview/protocol";

const admin = new URLSearchParams(location.hash.replace(/^#/, "")).get("admin") ?? location.origin;

if (window.parent !== window) {
  let browsing = false;
  const say = (message: object) => window.parent.postMessage({ version: PREVIEW_PROTOCOL_VERSION, ...message }, admin);
  const comments = new PageComments({
    doc: document,
    ignored: (node) => (node instanceof Element ? node : node.parentElement)?.closest("[data-aronia-ui]") != null,
    regions: (entry, path) =>
      [...document.querySelectorAll<HTMLElement>("[data-aronia]")].flatMap((element) => {
        const [of, locale = "", field] = element.dataset["aronia"]!.split(":");
        return of === entry && (path === undefined || field === path) && !element.hidden ? [{ element, locale }] : [];
      }),
    entries: () => [...document.querySelectorAll<HTMLElement>("[data-aronia]")].map((element) => element.dataset["aronia"]!.split(":")[0]!),
    quiet: () => browsing,
    select: (selection, write) => say({ type: "aronia:selection", selection, ...(write ? { write: true } : {}) }),
    chosen: (id, marker) => say({ type: "aronia:chosen", id, ...(marker ? { marker: true } : {}) }),
    marks: (marks) => say({ type: "aronia:marks", ...marks }),
  });
  window.addEventListener("message", (event) => {
    if (event.source !== window.parent || event.origin !== admin) return;
    browsing = readBrowse(event.data)?.on ?? browsing;
    const marks = readComments(event.data);
    if (marks !== null) comments.show(marks);
  });
  document.addEventListener("click", (event) => browsing && comments.click(event));
  document.addEventListener("pointermove", (event) => comments.move(event), { passive: true });
  document.documentElement.addEventListener("pointerleave", () => comments.move({ target: document.documentElement, clientX: -1, clientY: -1 }));
  window.addEventListener("scroll", () => comments.moved(), { passive: true });
  window.addEventListener("resize", () => comments.resized());
  new MutationObserver(() => comments.changed()).observe(document.querySelector("main")!, { childList: true, subtree: true, characterData: true });
  new ResizeObserver(() => comments.resized()).observe(document.body);
  // The page says it is ready once this is here too: what it names is what the admin relies on.
  document.dispatchEvent(new CustomEvent("aronia-demo:comments"));
}
