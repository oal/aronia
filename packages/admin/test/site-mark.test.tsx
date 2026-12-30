// Sites' marks (docs/spec/13-admin.md#structure): the letters and the tint a site gets when its favicon doesn't load, the
// favicon looked for once per origin (/favicon.ico, then /favicon.svg) and shown only once it has loaded, and the marks in
// the site switcher, on Content's site cards and in the changeset site chips.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { SiteMark } from "../src/components/SiteMark.js";
import { faviconsFor, type Favicons } from "../src/model/favicons.js";
import { markOrigin, SITE_TINTS, siteLetters, siteTint } from "../src/model/siteMark.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { libraryHost } from "../testing/fixtures.js";
import { axeViolations, fakeHost, renderAt, servicesFor, sizeWindow } from "./harness.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

/** A load that the test settles: each URL asked for, and a way to answer it. */
function scriptedLoads() {
  const asked: string[] = [];
  const pending = new Map<string, (loaded: boolean) => void>();
  return {
    asked,
    load: (url: string) => {
      asked.push(url);
      return new Promise<boolean>((resolve) => pending.set(url, resolve));
    },
    async answer(url: string, loaded: boolean) {
      const resolve = pending.get(url);
      if (!resolve) throw new Error(`${url} wasn't asked for`);
      pending.delete(url);
      await act(async () => {
        resolve(loaded);
        await Promise.resolve();
      });
    },
  };
}

/** Lets pending promise callbacks run. */
const settle = () => act(async () => new Promise((r) => setTimeout(r, 0)));

describe("a site's letters and tint", () => {
  it("takes the first letter of a one-word name and of the first two words of a longer one, upper-cased", () => {
    expect(siteLetters("Library")).toBe("L");
    expect(siteLetters("biblioteket")).toBe("B");
    expect(siteLetters("City Museum")).toBe("CM");
    expect(siteLetters("  the  big   site ")).toBe("TB");
    expect(siteLetters("Ørsta kommune")).toBe("ØK");
    expect(siteLetters("123 Studio")).toBe("1S");
    // A host (a site named by its origin) is one word; a word without a letter or digit doesn't count.
    expect(siteLetters("events.example.org")).toBe("E");
    expect(siteLetters("— News & Views")).toBe("NV");
    expect(siteLetters("")).toBe("?");
  });

  it("picks the same tint for an id every time, everywhere, and uses all eight", () => {
    expect([siteTint("main"), siteTint("events"), siteTint("museum"), siteTint("docs"), siteTint("shop")]).toEqual([1, 5, 6, 3, 2]);
    expect(siteTint("events")).toBe(siteTint("events"));
    const tints = new Set(Array.from({ length: 64 }, (_, i) => siteTint(`site-${i}`)));
    expect([...tints].sort()).toEqual(Array.from({ length: SITE_TINTS }, (_, i) => i + 1));
  });

  it("looks for the favicon at the site's origin, else its first locale's that has one", () => {
    expect(markOrigin({ id: "main", origin: "https://library.example.com" })).toBe("https://library.example.com");
    expect(markOrigin({ id: "j", origin: null, locales: ["en", "nb", "sv"], origins: { sv: "https://journal.example.se", nb: "https://journal.example.no/" } })).toBe(
      "https://journal.example.no",
    );
    expect(markOrigin({ id: "x", origin: null })).toBeNull();
    expect(markOrigin({ id: "x", origin: "not a url" })).toBeNull();
  });
});

describe("favicons", () => {
  it("tries /favicon.ico, then /favicon.svg, and remembers that neither loaded for the page's life", async () => {
    const loads = scriptedLoads();
    const favicons = faviconsFor({ load: loads.load });
    favicons.want("https://events.example.org");
    favicons.want("https://events.example.org");
    expect(loads.asked).toEqual(["https://events.example.org/favicon.ico"]);
    await loads.answer("https://events.example.org/favicon.ico", false);
    expect(loads.asked).toEqual(["https://events.example.org/favicon.ico", "https://events.example.org/favicon.svg"]);
    await loads.answer("https://events.example.org/favicon.svg", false);
    favicons.want("https://events.example.org");
    expect(loads.asked).toHaveLength(2);
    expect(favicons.get("https://events.example.org")).toBeNull();
  });

  it("keeps the first that loads, and tells the page", async () => {
    const loads = scriptedLoads();
    const favicons = faviconsFor({ load: loads.load });
    let told = 0;
    favicons.subscribe(() => told++);
    favicons.want("https://library.example.com");
    await loads.answer("https://library.example.com/favicon.ico", false);
    expect(favicons.get("https://library.example.com")).toBeNull();
    await loads.answer("https://library.example.com/favicon.svg", true);
    expect(favicons.get("https://library.example.com")).toBe("https://library.example.com/favicon.svg");
    expect(told).toBe(1);
  });

  it("shows the letters until the favicon has loaded, in the same box, then the favicon with no text alternative", async () => {
    const loads = scriptedLoads();
    const services = servicesFor(fakeHost(libraryHost()), { favicons: faviconsFor({ load: loads.load }) });
    render(
      <FakeAdmin services={services} queries={testQueryClient()}>
        <SiteMark site={{ id: "museum", origin: "https://museum.example.net" }} label="City Museum" size="lg" />
      </FakeAdmin>,
    );
    const letters = document.querySelector<HTMLElement>(".site-mark")!;
    expect(letters.dataset["mark"]).toBe("letters");
    expect(letters.textContent).toBe("CM");
    expect(letters.className).toContain("site-mark-lg");
    expect(letters.className).toContain(`site-tint-${siteTint("museum")}`);
    expect(letters.getAttribute("aria-hidden")).toBe("true");
    await waitFor(() => expect(loads.asked).toEqual(["https://museum.example.net/favicon.ico"]));
    await loads.answer("https://museum.example.net/favicon.ico", true);
    const mark = document.querySelector<HTMLElement>(".site-mark")!;
    expect(mark.dataset["mark"]).toBe("favicon");
    expect(mark.className).toContain("site-mark-lg");
    expect(mark.querySelector("img")?.getAttribute("src")).toBe("https://museum.example.net/favicon.ico");
    expect(mark.querySelector("img")?.getAttribute("alt")).toBe("");
  });

  it("leaves the letters, and no image, when the favicon doesn't load", async () => {
    const loads = scriptedLoads();
    const services = servicesFor(fakeHost(libraryHost()), { favicons: faviconsFor({ load: loads.load }) });
    render(
      <FakeAdmin services={services} queries={testQueryClient()}>
        <SiteMark site={{ id: "events", origin: "https://events.example.org" }} label="Events" />
      </FakeAdmin>,
    );
    await waitFor(() => expect(loads.asked).toHaveLength(1));
    await loads.answer("https://events.example.org/favicon.ico", false);
    await loads.answer("https://events.example.org/favicon.svg", false);
    expect(document.querySelector("img")).toBeNull();
    expect(document.querySelector<HTMLElement>(".site-mark")?.textContent).toBe("E");
  });
});

describe("marks where sites are named", () => {
  /** The library's favicon is its .svg (no .ico); the events site has none. Every load answers at once. */
  function libraryOnly(): { favicons: Favicons; asked: string[] } {
    const asked: string[] = [];
    return {
      asked,
      favicons: faviconsFor({
        load: (url) => {
          asked.push(url);
          return Promise.resolve(url === "https://library.example.com/favicon.svg");
        },
      }),
    };
  }

  it("marks every option of the switcher, and the chosen one in its button, looking once per origin", async () => {
    const { favicons, asked } = libraryOnly();
    renderAt("/admin/changesets", fakeHost(libraryHost({ twoSites: true })), { favicons });
    const switcher = (await screen.findAllByTestId("site-switcher"))[0]!;
    const button = within(switcher).getByRole("button");
    const chosenMark = () => switcher.querySelector<HTMLElement>(".site-switcher-mark .site-mark");
    // All sites: the neutral mark, beside the button, whose text is the site's name alone.
    expect(chosenMark()?.dataset["mark"]).toBe("all");
    expect(button.querySelector(".site-mark")).toBeNull();
    expect(button.textContent).toBe("All sites");
    fireEvent.click(button);
    const library = await screen.findByRole("option", { name: "Library" });
    await waitFor(() => expect(library.querySelector("img")?.getAttribute("src")).toBe("https://library.example.com/favicon.svg"));
    const events = screen.getByRole("option", { name: "Events" });
    expect(events.querySelector<HTMLElement>(".site-mark")?.textContent).toBe("E");
    expect(screen.getByRole("option", { name: "All sites" }).querySelector<HTMLElement>(".site-mark")?.dataset["mark"]).toBe("all");
    fireEvent.click(events);
    await waitFor(() => expect(chosenMark()?.dataset["mark"]).toBe("letters"));
    expect(chosenMark()?.textContent).toBe("E");
    expect(button.textContent).toBe("Events");
    // The chips in the list are marked too.
    const row = (await screen.findByText("Summer reading")).closest("tr")!;
    const chips = within(row).getByTestId("changeset-sites");
    expect(chips.querySelectorAll(".site-mark")).not.toHaveLength(0);
    await settle();
    // Two origins, each looked for once, however many marks name them.
    expect([...asked].sort()).toEqual([
      "https://events.example.org/favicon.ico",
      "https://events.example.org/favicon.svg",
      "https://library.example.com/favicon.ico",
      "https://library.example.com/favicon.svg",
    ]);
    expect(await axeViolations()).toEqual([]);
  });

  it("marks each changeset's site chips", async () => {
    const { favicons } = libraryOnly();
    renderAt("/admin/changesets", fakeHost(libraryHost({ twoSites: true })), { favicons });
    const row = (await screen.findByText("April programme")).closest("tr")!;
    const chips = within(row).getByTestId("changeset-sites");
    expect(chips.textContent).toContain("Touches Events and Library");
    await waitFor(() => expect(chips.querySelector("img")?.getAttribute("src")).toBe("https://library.example.com/favicon.svg"));
    const marks = [...chips.querySelectorAll<HTMLElement>(".site-mark")];
    expect(marks.map((m) => m.dataset["mark"])).toEqual(["letters", "favicon"]);
    expect(marks.every((m) => m.className.includes("site-mark-chip"))).toBe(true);
  });

  it("marks each site's card on Content's overview", async () => {
    const { favicons } = libraryOnly();
    renderAt("/admin/content", fakeHost(libraryHost({ twoSites: true, museum: true, nothingInReview: true })), { favicons });
    const library = await screen.findByTestId("site-card-main");
    await waitFor(() => expect(library.querySelector(".site-mark img")?.getAttribute("src")).toBe("https://library.example.com/favicon.svg"));
    const museum = screen.getByTestId("site-card-museum").querySelector<HTMLElement>(".site-mark")!;
    expect(museum.textContent).toBe("CM");
    expect(museum.className).toContain("site-mark-lg");
    expect(screen.getByTestId("site-card-events").querySelector(".site-mark")?.textContent).toBe("E");
    expect(await axeViolations()).toEqual([]);
  });
});
