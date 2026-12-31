// The Redirects view (13, #redirects) against the fake host: what it asks the core for, how it shows the answers, and that
// it makes, publishes and deletes through the operations every entry goes through. It holds no rule about redirects.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { checkAddress, pathOfAddress, readsAsAddress } from "../src/model/redirects.js";
import { useContentModel } from "../src/pages/content/ContentLayout.js";
import { RedirectForm } from "../src/pages/content/RedirectForm.js";
import { redirectsInput } from "../src/pages/content/Redirects.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { redirectIds, redirectsHost, type RedirectsOptions } from "../testing/redirectFixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { axeViolations, fakeHost, renderAt, servicesFor, type Answer, type Call, type Handler, type Json } from "./harness.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const VIEW = "/content/types/redirect";
const CS = "0195f3b0-1a2b-7c3d-8e4f-00000000c001";
const asked = (calls: readonly Call[], path: string) => calls.filter((c) => c.path.split("?")[0] === `${BASE}${path}`).map((c) => Object.fromEntries(new URL(c.path, "https://cms.example.com").searchParams));
const open = (search = "", options: RedirectsOptions = {}, over: (inner: Handler) => Handler = (inner) => inner) => {
  const host = fakeHost(over(redirectsHost(options)));
  return { host, ...renderAt(`${VIEW}${search}`, host) };
};
const rowOf = async (from: string) => (await screen.findByText(from, { selector: "td:first-child code" })).closest("tr")!;

describe("the redirects view", () => {
  it("lists what people made and what moved pages left, with where each leads and its status", async () => {
    open();
    const talks = await rowOf("/talks/*");
    expect(within(talks).getByText("Garden talk in April")).toBeTruthy();
    expect(within(talks).getByText("302")).toBeTruthy();
    expect(within(talks).getByText("Changed")).toBeTruthy();
    expect(within(talks).getByRole("link", { name: "/talks/*" }).getAttribute("href")).toBe(`/admin/entries/${redirectIds.talks}`);
    const catalogue = await rowOf("/catalogue");
    expect(within(catalogue).getByText("Another site")).toBeTruthy();
    // A moved page's is read-only: nothing to open, publish or delete.
    const moved = await rowOf("/visit/opening-hours");
    expect(within(moved).getByText("Page moved")).toBeTruthy();
    expect(within(moved).queryByRole("button")).toBeNull();
    expect(within(moved).queryByRole("link")).toBeNull();
    const gone = await rowOf("/board");
    expect(within(gone).getByText("The page isn't published")).toBeTruthy();
    const manualGone = await rowOf("/old-promo");
    expect(within(manualGone).getByText("410")).toBeTruthy();
    expect(within(manualGone).getByText("Gone (410), no target")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("keeps the search and the filters in the URL, and asks the core for them", async () => {
    const { host, router } = open("?status=draft&mine=1");
    await waitFor(() => expect(asked(host.calls, "/redirects").at(-1)).toMatchObject({ site: "main", status: "draft", editedBy: "me" }));
    cleanup();
    const next = open();
    await rowOf("/catalogue");
    fireEvent.change(screen.getByTestId("redirect-search"), { target: { value: "garden" } });
    await waitFor(() => expect(next.router.state.location.search).toMatchObject({ q: "garden" }));
    await waitFor(() => expect(asked(next.host.calls, "/redirects").at(-1)).toMatchObject({ q: "garden" }));
    await waitFor(() => expect(screen.queryByText("/catalogue")).toBeNull());
    // Words are searched for, never looked up.
    expect(asked(next.host.calls, "/redirects/check")).toEqual([]);
    expect(router).toBeTruthy();
    // Back (or a link) shows in the box.
    await act(() => next.router.navigate({ to: "/content/types/$type", params: { type: "redirect" }, search: {} }));
    await waitFor(() => expect(screen.getByTestId<HTMLInputElement>("redirect-search").value).toBe(""));
  });

  it("says what each filter asks for", () => {
    expect(redirectsInput("main", null, { origin: "moved" })).toEqual({ site: "main", origin: "moved" });
    // Neither a status nor an editor goes with what moved pages left.
    expect(redirectsInput("main", null, { origin: "moved", mine: true })).toEqual({ site: "main", editedBy: "me" });
    expect(redirectsInput("main", CS, { deleted: true, q: "  a " })).toEqual({ site: "main", q: "a", status: "deleted", changeset: CS });
  });

  it("reads past empty pages while the core still has more to look through", async () => {
    let pages = 0;
    open("?q=news", {}, (inner) => (call) => {
      if (call.path.split("?")[0] !== `${BASE}/redirects`) return inner(call);
      pages++;
      const answer = inner(call) as { status: number; body: { items: Json[]; next: string | null } };
      return pages < 4 ? { status: 200, body: { ...answer.body, items: [], next: String(0) } } : answer;
    });
    await rowOf("/summer-reading-2025");
    expect(pages).toBe(4);
  });

  it("restores a deleted redirect after what restoring would do", async () => {
    const { host } = open("?deleted=1");
    const row = await rowOf("/winter-exhibition");
    fireEvent.click(within(row).getByRole("button", { name: "Restore" }));
    const dialog = await screen.findByRole("alertdialog").catch(() => screen.findByRole("dialog"));
    const confirm = within(dialog).getByRole<HTMLButtonElement>("button", { name: /^Restore/ });
    await waitFor(() => expect(confirm.disabled).toBe(false));
    fireEvent.click(confirm);
    await waitFor(() => expect(host.calls.some((c) => c.path === `${BASE}/entries/${redirectIds.exhibition}/restore` && c.method === "POST")).toBe(true));
    await waitFor(() => expect(screen.queryByText("/winter-exhibition")).toBeNull());
  });

  it("offers nothing to someone who only reads", async () => {
    open("?q=%2Fhours", { readsOnly: true });
    await screen.findByText("Nothing answers here");
    expect(screen.queryByRole("button", { name: /(new|create) redirect/i })).toBeNull();
    cleanup();
    open("", { readsOnly: true });
    const row = await rowOf("/talks/*");
    expect(within(row).queryByRole("button")).toBeNull();
  });
});

describe("looking an address up", () => {
  it("says when an address differs only in letter case from the one that answered", async () => {
    open("?q=%2FABOUT-US", {}, (inner) => (call) =>
      call.path.startsWith(`${BASE}/redirects/check`)
        ? { status: 200, body: { site: "main", outcome: "page", steps: [
          { address: "/ABOUT-US", locale: "en", redirect: { origin: "letterCase", from: "/about-us", status: 301, location: "/about-us" } },
          { address: "/about-us", locale: "en", page: { id: "0195f3b0-0000-7000-8000-000000000009", type: "landingPage", title: "About us", url: "/about-us", locale: "en", visibility: [] } },
        ] } }
        : inner(call),
    );
    const trace = await screen.findByTestId("address-trace");
    expect(within(trace).getByRole("heading").textContent).toBe("Leads to About us");
    expect(trace.textContent).toContain("The same address as /about-us in another letter case, 301.");
    expect(within(trace).getAllByRole("listitem").map((li) => li.querySelector("code")?.textContent)).toEqual(["/ABOUT-US", "/about-us"]);
  });

  it("knows an address from words", () => {
    expect(["/a", "/Old_Dir/v1.2", "https://example.com", "HTTP://example.com/a"].every(readsAsAddress)).toBe(true);
    expect(["a", "garden talk", "https://", "example.com/a", ""].some(readsAsAddress)).toBe(false);
    expect(pathOfAddress(" https://example.com/a%20b?c=1#d ")).toBe("/a%20b?c=1#d");
    expect(pathOfAddress("/a")).toBe("/a");
    expect(pathOfAddress("/Old_Dir/v1.2/Page")).toBe("/Old_Dir/v1.2/Page");
  });

  it("shows each step, how it ends, and that a chain could be shorter", async () => {
    const { host } = open("?q=%2Fwhen-open");
    const trace = await screen.findByTestId("address-trace");
    expect(within(trace).getByRole("heading").textContent).toBe("Leads to Opening hours");
    const steps = within(trace).getAllByRole("listitem").map((li) => li.querySelector("code")?.textContent);
    expect(steps).toEqual(["/when-open", "/visit/opening-hours", "/opening-hours"]);
    expect(within(trace).getByText(/The page moved, 301\./)).toBeTruthy();
    expect(within(trace).getByTestId("redirect-chain").textContent).toContain("Visitors are sent on 2 times. You could lead /when-open straight to Opening hours.");
    expect(within(trace).queryByTestId("redirect-offer")).toBeNull();
    expect(screen.getByTestId("address-verdict").textContent).toBe("/when-open: Leads to Opening hours");
    expect(asked(host.calls, "/redirects/check")).toEqual([{ address: "/when-open", site: "main" }]);
    expect(await axeViolations()).toEqual([]);
  });

  it.each([
    ["/contact", "A page answers here", "page"],
    ["/catalogue", "Leads to another site", "elsewhere"],
    ["/fair", "Goes round in a loop", "loop"],
    ["/board", "What was here isn't published any more", "gone"],
    ["/hours", "Nothing answers here", "nothing"],
  ])("says how %s ends", async (address, verdict, outcome) => {
    open(`?q=${encodeURIComponent(address)}`);
    const trace = await screen.findByTestId("address-trace");
    expect(within(trace).getByRole("heading").textContent).toBe(verdict);
    expect(trace.getAttribute("data-outcome")).toBe(outcome);
    expect(within(trace).queryByTestId("redirect-chain")).toBeNull();
    expect(within(trace).queryByTestId("redirect-offer") !== null).toBe(outcome === "nothing" || outcome === "gone");
  });

  it("says an address ends at a 410 gone redirect, with no offer to replace it", async () => {
    open("?q=%2Fold-promo");
    const trace = await screen.findByTestId("address-trace");
    expect(within(trace).getByRole("heading").textContent).toBe("Gone for good (410)");
    expect(trace.getAttribute("data-outcome")).toBe("gone");
    expect(trace.textContent).toContain("Answers 410 Gone with no target.");
    expect(trace.textContent).toContain("Visitors get the site's not-found page with status 410.");
    expect(within(trace).queryByTestId("redirect-offer")).toBeNull();
  });

  it("says a redirect chain ending at a 410 ends at a gone redirect", async () => {
    open("?q=%2Fa-gone");
    const trace = await screen.findByTestId("address-trace");
    expect(within(trace).getByRole("heading").textContent).toBe("Ends at a 410 gone redirect");
    expect(trace.getAttribute("data-outcome")).toBe("gone");
    expect(trace.textContent).toContain("Answers 410 Gone with no target.");
    expect(within(trace).queryByTestId("redirect-offer")).toBeNull();
  });

  it("shows a drafted 410 waiting to be published", async () => {
    open("?q=%2Fdraft-gone");
    const waiting = await screen.findByTestId("redirect-waiting");
    expect(waiting.textContent).toContain("A redirect that answers 410 Gone at /draft-gone is waiting to be published.");
    expect(waiting.querySelector("code")?.textContent).toBe("/draft-gone");
  });

  it("offers the redirect that waits to be published in place of a new one, and publishes it", async () => {
    const { host } = open("?q=%2Fsummer-reading-2025");
    const waiting = await screen.findByTestId("redirect-waiting");
    expect(waiting.textContent).toContain("A redirect from /summer-reading-2025 to News is waiting to be published.");
    expect(screen.queryByTestId("redirect-offer")).toBeNull();
    fireEvent.click(within(waiting).getByRole("button", { name: "Publish the redirect from /summer-reading-2025" }));
    const dialog = await screen.findByRole("dialog");
    const publish = await within(dialog).findByRole<HTMLButtonElement>("button", { name: "Publish this entry" });
    await waitFor(() => expect(publish.disabled).toBe(false));
    fireEvent.click(publish);
    await waitFor(() => expect(host.calls.filter((c) => c.path.startsWith(`${BASE}/entries/${redirectIds.summer}/publish`) && !c.path.includes("dryRun") && c.confirmToken === "ct_publish")).toHaveLength(1));
    await waitFor(() => expect(within(screen.getByTestId("address-trace")).getByRole("heading").textContent).toBe("Leads to News"));
  });

  it("in a type with languages, publishes the language of its row and leaves the others as drafts", async () => {
    const { host } = open("?q=summer", {}, (inner) => (call) => {
      const answer = inner(call) as Answer | undefined;
      const path = call.path.split("?")[0]!.slice(BASE.length);
      const body = answer?.body as { [key: string]: Json };
      if (path === "/schema") {
        const manifest = body["manifest"] as { types: { key: string; [key: string]: Json }[] };
        return { ...answer!, body: { ...body, manifest: { ...manifest, types: manifest.types.map((type) => (type.key === "redirect" ? { ...type, fields: (type["fields"] as { [key: string]: Json }[]).map((field) => (field["key"] === "to" ? { ...field, localized: true } : field)) } : type)) } } };
      }
      if (path === "/redirects") {
        const items = body["items"] as { entry: { [key: string]: Json } }[];
        return { ...answer!, body: { ...body, items: items.map((item) => ({ ...item, entry: { ...item.entry, locale: "nb", locales: ["en", "nb"] } })) } };
      }
      if (path === `/entries/${redirectIds.summer}/drafts`) {
        const draft = (locale: string): Json => ({ changeset: null, locale, revision: 2, changedFields: ["from"], conflicts: 0, updatedBy: null, updatedAt: "2026-05-04T08:00:00Z" });
        return { status: 200, body: { entry: redirectIds.summer, items: [draft("en"), draft("nb")], changes: [] } };
      }
      if (path === `/entries/${redirectIds.summer}/publish`) {
        const locales = (call.body as { locales: string[] }).locales;
        return { ...answer!, body: { ...body, published: { version: "v2", number: 2, routes: [], parts: locales.map((locale) => ({ locale, version: "v2", number: 2 })), locales } } };
      }
      return answer;
    });
    fireEvent.click(within(await rowOf("/summer-reading-2025")).getByRole("button", { name: "Publish the redirect from /summer-reading-2025" }));
    const dialog = await screen.findByRole("dialog");
    const ticked = (locale: string) => within(within(dialog).getByTestId(`publish-language-${locale}`)).getByRole<HTMLInputElement>("checkbox").checked;
    await waitFor(() => expect(["en", "nb"].map(ticked)).toEqual([false, true]));
    const publish = within(dialog).getByTestId<HTMLButtonElement>("publish-confirm");
    await waitFor(() => expect(publish.disabled).toBe(false));
    fireEvent.click(publish);
    const sent = () => host.calls.filter((c) => c.path === `${BASE}/entries/${redirectIds.summer}/publish`);
    await waitFor(() => expect(sent().map((c) => (c.body as { locales?: Json }).locales)).toEqual([["nb"]]));
  });

  it("shows the core's refusal of an address", async () => {
    open("?q=https%3A%2F%2Fother.example.net%2Fa", {}, (inner) => (call) =>
      call.path.startsWith(`${BASE}/redirects/check`) ? { status: 400, body: { code: "badInput", reason: "badInput", title: "Refused", status: 400, detail: "other.example.net is none of the sites here.", hint: null } } : inner(call),
    );
    expect(await screen.findByText(/other\.example\.net is none of the sites here/)).toBeTruthy();
    expect(await screen.findByText("No redirects match.")).toBeTruthy();
    // Cleared from there as well as from the panel.
    fireEvent.click(within(screen.getByRole("main")).getByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(screen.queryByText("No redirects match.")).toBeNull());
  });
});

describe("a new redirect", () => {
  it("is made from the address nothing answers at, to a page, as a draft that can be published", async () => {
    const { host } = open("?q=%2Fhours");
    fireEvent.click(await screen.findByTestId("redirect-offer"));
    const form = await screen.findByTestId("redirect-add");
    expect(within(form).getByLabelText<HTMLInputElement>("From").value).toBe("/hours");
    expect(within(form).getByRole<HTMLButtonElement>("button", { name: "Create redirect" }).disabled).toBe(true);
    fireEvent.click(within(form).getByTestId("redirect-pick"));
    const picker = await screen.findByRole("dialog");
    fireEvent.click(await within(picker).findByText("Garden talk in April"));
    await waitFor(() => expect(within(form).getByTestId("redirect-page").textContent).toContain("Garden talk in April"));
    fireEvent.click(within(form).getByRole("button", { name: "Create redirect" }));
    await waitFor(() => expect(host.calls.some((c) => c.path === `${BASE}/entries` && c.method === "POST")).toBe(true));
    const made = host.calls.find((c) => c.path === `${BASE}/entries` && c.method === "POST")!;
    expect(made.idempotencyKey).toBeTruthy();
    expect(made.body).toEqual({ type: "redirect", site: "main", target: "shared", fields: { from: "/hours", to: { kind: "internal", ref: { id: expect.any(String), type: "landingPage" }, anchor: null, query: null } } });
    const notice = await screen.findByTestId("redirect-made");
    expect(notice.textContent).toContain("The redirect from /hours is created");
    expect(screen.queryByTestId("redirect-add")).toBeNull();
    // The address is looked up again: the draft waits there now, and is offered once.
    const waiting = await screen.findByTestId("redirect-waiting");
    expect(within(waiting).getByRole("button", { name: "Publish the redirect from /hours" })).toBeTruthy();
    await waitFor(() => expect(within(notice).queryByRole("button")).toBeNull());
  });

  it("takes a typed address and a status, in the changeset worked in", async () => {
    sessionStorage.setItem("aronia:changeset", CS);
    const { host } = open(`?changeset=${CS}`);
    fireEvent.click(await screen.findByRole("button", { name: "New redirect" }));
    const form = await screen.findByTestId("redirect-add");
    fireEvent.change(within(form).getByLabelText("From"), { target: { value: "https://library.example.com/old%20page" } });
    fireEvent.change(within(form).getByLabelText("Leads to"), { target: { value: "https://example.org/new" } });
    fireEvent.click(within(form).getByRole("button", { name: "Create redirect" }));
    expect(within(await screen.findByTestId("redirect-made")).getByRole("link", { name: "Open /old%20page" })).toBeTruthy();
    const body = host.calls.find((c) => c.path === `${BASE}/entries` && c.method === "POST")!.body as { [key: string]: Json };
    expect(body["fields"]).toEqual({ from: "/old%20page", to: { kind: "external", href: "https://example.org/new" } });
  });

  it("makes a 410 gone redirect with no target", async () => {
    const { host } = open();
    fireEvent.click(await screen.findByRole("button", { name: "New redirect" }));
    const form = await screen.findByTestId("redirect-add");
    fireEvent.change(within(form).getByLabelText("From"), { target: { value: "/old-promo-2" } });
    fireEvent.click(within(form).getByRole("button", { name: /301 Permanent/ }));
    fireEvent.click(await screen.findByRole("option", { name: "410 Gone, no target" }));
    expect(within(form).getByTestId("redirect-gone")).toBeTruthy();
    expect(within(form).queryByLabelText("Leads to")).toBeNull();
    fireEvent.click(within(form).getByRole("button", { name: "Create redirect" }));
    await waitFor(() => expect(host.calls.some((c) => c.path === `${BASE}/entries` && c.method === "POST")).toBe(true));
    const made = host.calls.find((c) => c.path === `${BASE}/entries` && c.method === "POST")!;
    expect(made.body).toEqual({ type: "redirect", site: "main", target: "shared", fields: { from: "/old-promo-2", status: 410 } });
  });

  it("asks the core whose address a pasted URL is, and makes nothing from another site's", async () => {
    const { host } = open("", {}, (inner) => (call) =>
      call.path.startsWith(`${BASE}/redirects/check`) ? { status: 404, body: { code: "not_found", reason: "host", title: "Refused", status: 404, detail: "No site served here has the host 'other.example.net'.", hint: null } } : inner(call),
    );
    fireEvent.click(await screen.findByRole("button", { name: "New redirect" }));
    const form = await screen.findByTestId("redirect-add");
    fireEvent.change(within(form).getByLabelText("From"), { target: { value: "https://other.example.net/a" } });
    fireEvent.change(within(form).getByLabelText("Leads to"), { target: { value: "/b" } });
    fireEvent.click(within(form).getByRole("button", { name: "Create redirect" }));
    await within(form).findByText(/No site served here has the host/);
    expect(asked(host.calls, "/redirects/check")).toEqual([{ address: "https://other.example.net/a", site: "main" }]);
    expect(host.calls.some((c) => c.path === `${BASE}/entries` && c.method === "POST")).toBe(false);
    expect(within(form).getByLabelText<HTMLInputElement>("From").value).toBe("https://other.example.net/a");
  });

  it("takes the locale a URL's host says, not the one chosen", async () => {
    const made = vi.fn();
    const host = fakeHost((call) =>
      call.path.startsWith(`${BASE}/redirects/check`)
        ? { status: 200, body: { site: "journal", outcome: "nothing", steps: [{ address: "https://example.se/a", locale: "sv", redirect: { origin: "alias", from: "https://example.se", status: 308, location: "https://journal.example.se/a" } }, { address: "/a", locale: "sv" }] } }
        : redirectsHost()(call),
    );
    const Form = () => {
      const { model } = useContentModel();
      const type = model?.types.get("redirect");
      return model && type ? <RedirectForm model={model} type={type} site="journal" locales={["en", "sv"]} from="" locale={null} onCreated={made} onCancel={() => {}} /> : null;
    };
    render(
      <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
        <StoryRouter path="/content/types/redirect">
          <Form />
        </StoryRouter>
      </FakeAdmin>,
    );
    const form = await screen.findByTestId("redirect-add");
    fireEvent.change(within(form).getByLabelText("From"), { target: { value: "https://example.se/a" } });
    fireEvent.change(within(form).getByLabelText("Leads to"), { target: { value: "/b" } });
    fireEvent.click(within(form).getByRole("button", { name: "Create redirect" }));
    await waitFor(() => expect(made).toHaveBeenCalled());
    expect(host.calls.find((c) => c.path === `${BASE}/entries` && c.method === "POST")!.body).toMatchObject({ site: "journal", fields: { from: "/a", fromLocale: "sv" } });
  });

  it("names the chosen locale for a URL when no origin says one", async () => {
    const calls: unknown[] = [];
    const missing = { status: 400, body: { code: "usage", reason: "missingLocale", title: "Usage", status: 400, detail: "name it", hint: null } };
    const { api } = servicesFor(
      fakeHost((call) => {
        const q = new URL(call.path, "http://x").searchParams;
        calls.push(Object.fromEntries(q));
        return q.get("locale") ? { status: 200, body: { site: "main", outcome: "nothing", steps: [{ address: "/a", locale: "sv" }] } } : missing;
      }),
    );
    expect((await checkAddress(api, { site: "main", address: "https://example.se/a" }, "sv")).steps[0]!.locale).toBe("sv");
    expect(calls).toEqual([{ site: "main", address: "https://example.se/a" }, { site: "main", address: "https://example.se/a", locale: "sv" }]);
    await expect(checkAddress(api, { site: "main", address: "https://example.se/a" }, null)).rejects.toMatchObject({ reason: "missingLocale" });
  });

  it("keeps what was typed when the core refuses, and Escape closes the form", async () => {
    open("", {}, (inner) => (call) =>
      call.method === "POST" && call.path === `${BASE}/entries` ? { status: 409, body: { code: "conflict", reason: "redirectExists", title: "Refused", status: 409, detail: "A redirect from /a exists already.", hint: null } } : inner(call),
    );
    fireEvent.click(await screen.findByRole("button", { name: "New redirect" }));
    const form = await screen.findByTestId("redirect-add");
    fireEvent.change(within(form).getByLabelText("From"), { target: { value: "/a" } });
    fireEvent.change(within(form).getByLabelText("Leads to"), { target: { value: "/b" } });
    fireEvent.click(within(form).getByRole("button", { name: "Create redirect" }));
    await within(form).findByText(/A redirect from \/a exists already/);
    expect(within(form).getByLabelText<HTMLInputElement>("Leads to").value).toBe("/b");
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(within(form).getByLabelText("From"), { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("redirect-add")).toBeNull());
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "New redirect" }));
  });

  it("deletes one after what deleting would do", async () => {
    const { host } = open();
    const row = await rowOf("/catalogue");
    fireEvent.click(within(row).getByRole("button", { name: "Delete the redirect from /catalogue" }));
    const dialog = await screen.findByRole("alertdialog").catch(() => screen.findByRole("dialog"));
    const confirm = within(dialog).getByRole<HTMLButtonElement>("button", { name: /^Delete/ });
    await waitFor(() => expect(confirm.disabled).toBe(false));
    fireEvent.click(confirm);
    await waitFor(() => expect(host.calls.some((c) => c.path === `${BASE}/entries/${redirectIds.catalogue}/delete` && c.confirmToken === "ct_delete")).toBe(true));
    await waitFor(() => expect(screen.queryByText("/catalogue")).toBeNull());
  });
});
