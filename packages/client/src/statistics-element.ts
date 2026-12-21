// The elements a server-rendered page counts itself with (docs/spec/07-frontend.md#statistics), defined when this module
// is imported; importing it twice, or on a server, does nothing:
//
//   <aronia-statistics entry="0195…" locale="en"></aronia-statistics>    a view of the entry
//   <aronia-statistics missing></aronia-statistics>                      the address is missing
//   <aronia-search term="…" locale="en" results="5">…</aronia-search>    a search, and the click on a link in or at a
//                                                                        [data-aronia-entry] inside it

import { countMissing, countSearches, countView } from "./statistics.js";

function define(): void {
  /** What the last `<aronia-statistics>` counted: the same element, or one like it, connected again doesn't count again. */
  let counted: string | undefined;

  class AroniaStatisticsElement extends HTMLElement {
    connectedCallback(): void {
      const missing = this.hasAttribute("missing");
      const entry = this.getAttribute("entry");
      const locale = this.getAttribute("locale");
      if (!missing && (!entry || !locale)) return;
      const page = `${missing ? "" : `${entry} ${locale} `}${location.pathname}`;
      if (page === counted) return;
      counted = page;
      if (missing) countMissing();
      else countView({ entry: entry!, locale: locale! });
    }

    disconnectedCallback(): void {
      // A client router swapped the page. When the next one has no element, coming back to this one is a view again.
      setTimeout(() => {
        if (document.querySelector("aronia-statistics") === null) counted = undefined;
      });
    }
  }

  // One counter for the page, so that the same search connected again isn't a new one.
  const searches = countSearches();

  class AroniaSearchElement extends HTMLElement {
    #opened = (event: MouseEvent): void => {
      // The middle button opens a link too, and comes as an auxclick.
      if (event.type === "auxclick" && event.button !== 1) return;
      const link = event.target instanceof Element ? event.target.closest("a[href]") : null;
      const entry = link?.closest("[data-aronia-entry]");
      if (entry && this.contains(entry)) searches.clicked(entry.getAttribute("data-aronia-entry")!);
    };

    connectedCallback(): void {
      this.addEventListener("click", this.#opened);
      this.addEventListener("auxclick", this.#opened);
      searches.results({ term: this.getAttribute("term") ?? "", locale: this.getAttribute("locale") ?? "", results: Number(this.getAttribute("results")), settled: true });
    }

    disconnectedCallback(): void {
      this.removeEventListener("click", this.#opened);
      this.removeEventListener("auxclick", this.#opened);
    }
  }

  customElements.define("aronia-statistics", AroniaStatisticsElement);
  customElements.define("aronia-search", AroniaSearchElement);
}

if (typeof customElements !== "undefined" && !customElements.get("aronia-statistics")) define();
