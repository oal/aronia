// Deleting or unpublishing something in use: the dialog says where, and what happens there, before the act; never that nothing
// uses it while it doesn't know. And what a field says once its picture or entry is gone.
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { EntryActionDialog, type EntryAction } from "../src/pages/content/EntryActions.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { changesets, planHash, schemaHost } from "../testing/fixtures.js";
import { USED, useIds, useOf, requestEntry, usedHost, type UsedOptions } from "../testing/usesFixtures.js";
import { ProblemNotice } from "../src/components/Problem.js";
import { AroniaError } from "@aronia-cms/client";
import { axeViolations, fakeHost, servicesFor, type Handler } from "./harness.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const [garden, about, home, news, board] = useIds;
const five = [garden, about, home, news, board].map((id, i) => useOf(id, `Page ${i + 1}`));

async function open(options: UsedOptions | Handler, action: EntryAction = "delete", { changeset = null, languages = ["en"] }: { changeset?: string | null; languages?: string[] } = {}) {
  const host = fakeHost(typeof options === "function" ? options : usedHost(options));
  const onDone = vi.fn();
  render(
    <FakeAdmin services={servicesFor(host, { browserLanguages: languages })} queries={testQueryClient()}>
      <StoryRouter path="/content">
        <EntryActionDialog action={action} entry={USED} title="Opening hours" changeset={changeset} onClose={() => undefined} onDone={onDone} />
      </StoryRouter>
    </FakeAdmin>,
  );
  const dialog = await screen.findByTestId("entry-action-dialog");
  return { host, dialog, onDone, confirm: () => within(dialog).getByTestId("entry-action-confirm") as HTMLButtonElement };
}

describe("before an entry is deleted or unpublished", () => {
  it("says which pages use it, links them, and says what happens there", async () => {
    const { dialog, confirm, onDone } = await open({ uses: [useOf(garden, "Garden talk"), useOf(garden, "Garden talk", { locale: "nb" }), useOf(about, "About us", { kind: "richTextLink" }), useOf(home, "Home", { published: false })] });
    const uses = await within(dialog).findByTestId("uses");
    await waitFor(() => expect(uses.textContent).toContain("Used on 3 pages"));
    expect(within(uses).getAllByRole("link").map((a) => [a.textContent, new URL((a as HTMLAnchorElement).href).pathname])).toEqual([
      ["Garden talk", `/admin/entries/${garden}`],
      ["About us", `/admin/entries/${about}`],
      ["Home", `/admin/entries/${home}`],
    ]);
    expect(uses.textContent).toContain("It disappears from there on the site at once.");
    expect(uses.textContent).toContain("Links to it in text become plain text");
    expect(uses.textContent).toContain("the draft will say that it was deleted");
    expect(await axeViolations()).toEqual([]);
    await waitFor(() => expect(confirm().disabled).toBe(false));
    expect(dialog.contains(document.activeElement)).toBe(true);
    fireEvent.click(confirm());
    await waitFor(() => expect(onDone).toHaveBeenCalledOnce());
  });

  it("says one page as one, for an unpublish too", async () => {
    const { dialog } = await open({ uses: [useOf(garden, "Garden talk")] }, "unpublish");
    expect((await within(dialog).findByTestId("uses")).textContent).toContain("Used on 1 page");
  });

  it("links the first three and counts the rest, and says more where there are more than it read", async () => {
    const all = await open({ uses: five });
    let uses = await within(all.dialog).findByTestId("uses");
    await waitFor(() => expect(uses.textContent).toContain("Used on 5 pages"));
    expect(within(uses).getAllByRole("link")).toHaveLength(3);
    expect(uses.textContent).toContain("and 2 more");
    cleanup();
    const some = await open({ uses: five, more: true });
    uses = await within(some.dialog).findByTestId("uses");
    await waitFor(() => expect(uses.textContent).toContain("Used on more than 5 pages"));
    expect(uses.textContent).toContain("and more");
  });

  it("names what must have it when the core refuses, instead of the core's words", async () => {
    const { dialog, confirm } = await open({ refused: true, uses: [useOf(garden, "Garden talk", { required: true }), useOf(news, "News")] });
    await within(dialog).findByText("Content on the site needs it: “Garden talk”. It can't be deleted before something else is chosen there.");
    expect(dialog.textContent).not.toContain("Published content requires");
    expect(dialog.textContent).not.toContain("disappears");
    expect(confirm().disabled).toBe(true);
  });

  it("says that something out of sight must have it, without naming it", async () => {
    const { dialog } = await open({ refused: true }, "unpublish");
    await within(dialog).findByText(/Content you don't have access to needs it, so it can't be unpublished now/);
    expect(dialog.textContent).not.toContain(garden);
    expect(within(dialog).queryByTestId("uses-none")).toBeNull();
  });

  it("claims nothing while it reads, and can't be confirmed yet", async () => {
    const { dialog, confirm } = await open({ reading: "waits" });
    await within(dialog).findByText("Checking where it is used…");
    expect(within(dialog).queryByTestId("uses-none")).toBeNull();
    expect(confirm().disabled).toBe(true);
  });

  it("says that it couldn't check, and checks again", async () => {
    let fails = true;
    const { dialog, confirm } = await open((call) => usedHost(fails ? { reading: "fails" } : { uses: [useOf(garden, "Garden talk")] })(call));
    const failed = await within(dialog).findByTestId("uses-failed");
    expect(failed.textContent).toContain("It may be in use on the site.");
    expect(within(dialog).queryByTestId("uses-none")).toBeNull();
    await waitFor(() => expect(confirm().disabled).toBe(false));
    fails = false;
    fireEvent.click(within(failed).getByRole("button", { name: "Try again" }));
    expect((await within(dialog).findByTestId("uses")).textContent).toContain("Used on 1 page");
  });

  it("says no more than that nothing the person can see uses it", async () => {
    const { dialog } = await open({});
    expect((await within(dialog).findByTestId("uses-none")).textContent).toBe("Nothing you can see uses it, on the site or in the draft. Other requests aren't checked.");
  });

  it("says in a request that it happens when that is published", async () => {
    const { dialog, host } = await open({ uses: [useOf(garden, "Garden talk", { required: true }), useOf(about, "About us")] }, "delete", { changeset: changesets.april, languages: ["nb-NO"] });
    const uses = await within(dialog).findByTestId("uses");
    await waitFor(() => expect(uses.textContent).toContain("Brukt på 2 sider"));
    expect(uses.textContent).toContain("Innhold på nettstedet trenger den: «Garden talk». Forespørselen kan ikke publiseres før noe annet er valgt der.");
    expect(uses.textContent).toContain("når forespørselen publiseres");
    expect(host.calls.find((c) => c.path.includes("/references"))!.path).toContain(`changeset=${changesets.april}`);
  });
});

describe("what the dialog knows", () => {
  const inRequest = (options: UsedOptions, act: EntryAction = "delete") => open(options, act, { changeset: changesets.april });

  it.each([
    ["a field it changes", requestEntry(garden, { fields: ["image"] })],
    ["a page it deletes", requestEntry(garden, { kind: "delete" })],
    ["a page it unpublishes", requestEntry(garden, { kind: "unpublish" })],
  ])("leaves out what the request itself takes away: %s", async (_, entry) => {
    const { dialog } = await inRequest({ request: [entry], uses: [useOf(garden, "Garden talk", { required: true })] });
    expect((await within(dialog).findByTestId("uses-none")).textContent).toContain("in this request");
    expect(dialog.textContent).not.toContain("can't be published");
  });

  it.each([
    ["another field", { path: "gallery[k1]" }, { fields: ["image"] }],
    ["another language", { locale: "nb" }, { fields: ["image"] }],
    ["the request's own draft", { published: false, changeset: changesets.april }, { fields: ["image"] }],
  ])("keeps what the request doesn't take away: %s", async (_, use, change) => {
    const { dialog } = await inRequest({ request: [requestEntry(garden, change)], uses: [useOf(garden, "Garden talk", use)] });
    expect((await within(dialog).findByTestId("uses")).textContent).toContain("Used on 1 page");
  });

  it("reads the uses again when the press is refused, and names what came meanwhile", async () => {
    const { dialog, confirm, onDone } = await open({ refusedLater: { uses: [useOf(news, "News", { required: true })] } });
    await within(dialog).findByTestId("uses-none");
    await waitFor(() => expect(confirm().disabled).toBe(false));
    fireEvent.click(confirm());
    await within(dialog).findByText("Content on the site needs it: “News”. It can't be deleted before something else is chosen there.");
    expect(dialog.textContent).not.toContain("don't have access");
    expect(onDone).not.toHaveBeenCalled();
  });

  it("says that other requests aren't checked, with uses too, in both languages", async () => {
    const en = await open({ uses: [useOf(garden, "Garden talk")] });
    await within(en.dialog).findByText("Other requests aren't checked.");
    cleanup();
    const nb = await open({}, "delete", { languages: ["nb-NO"] });
    expect((await within(nb.dialog).findByTestId("uses-none")).textContent).toContain("Andre forespørsler er ikke sjekket.");
  });

  it("links what must have it before the rest, by its type where it has no title", async () => {
    const { dialog } = await open({ refused: true, uses: [...five.slice(0, 4), useOf(board, null, { required: true })] });
    const uses = await within(dialog).findByTestId("uses");
    await waitFor(() => expect(uses.textContent).toContain("Used on 5 pages"));
    const items = within(uses).getAllByRole("listitem");
    expect(within(items[0]!).getByRole("link").textContent).toBe("Landing page");
    expect(items[1]!.textContent).toBe("Page 1Landing page");
    expect(uses.textContent).toContain("needs it: “Landing page”.");
    expect(uses.textContent).not.toContain("Untitled");
    expect(await axeViolations()).toEqual([]);
  });

  it("doesn't say what would happen when the act is refused for something else", async () => {
    const { dialog } = await open({ liveChildren: true, uses: [useOf(garden, "Garden talk"), useOf(about, "About us", { kind: "richTextLink" }), useOf(home, "Home", { published: false })] });
    const uses = await within(dialog).findByTestId("uses");
    await waitFor(() => expect(within(dialog).getByRole("alert")).toBeTruthy());
    expect(uses.textContent).toContain("Used on 3 pages");
    for (const said of ["disappears", "plain text", "the draft will"]) expect(uses.textContent).not.toContain(said);
  });

  it("says what happens to a link in a draft's text", async () => {
    const { dialog } = await open({ uses: [useOf(garden, "Garden talk", { kind: "richTextLink", published: false })] });
    expect((await within(dialog).findByTestId("uses")).textContent).toContain("Links to it in a draft's text become plain text when the draft is published.");
    cleanup();
    const taken = await open({ uses: [useOf(garden, "Garden talk", { kind: "richTextLink", published: false })] }, "unpublish");
    expect((await within(taken.dialog).findByTestId("uses")).textContent).toContain("Drafts that use it keep it");
  });

  it("says so when it stopped reading before it found a use", async () => {
    const { dialog, host } = await open({ more: true });
    expect((await within(dialog).findByTestId("uses-unfinished")).textContent).toContain("It may be in use on the site.");
    expect(within(dialog).queryByTestId("uses-none")).toBeNull();
    expect(host.calls.filter((c) => c.path.includes("/references"))).toHaveLength(5);
  });
});

describe("a content model that waits to be changed", () => {
  const pending = new AroniaError({ type: "about:blank", title: "Unavailable", status: 503, code: "unavailable", reason: "schemaPending", detail: "The schema hasn't been applied.", hint: "Run 'schema.apply'.", fix: null, errors: [] });
  const show = (handler: Handler) => {
    const host = fakeHost(handler);
    render(
      <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
        <StoryRouter path="/content">
          <ProblemNotice error={pending} />
        </StoryRouter>
      </FakeAdmin>,
    );
    return host;
  };

  it("links the plan instead of naming a command", async () => {
    show(schemaHost());
    const link = (await screen.findByTestId("waiting-plan")) as HTMLAnchorElement;
    expect(new URL(link.href).pathname).toBe(`/admin/schema/plans/${planHash}`);
    expect(document.body.textContent).not.toContain("schema.apply");
  });

  it("links nothing for someone who may not read the plan", async () => {
    const host = show(usedHost());
    await screen.findByText("Nothing can be saved or published before the changes to it are applied.");
    await waitFor(() => expect(host.calls.some((c) => c.path.endsWith("/access"))).toBe(true));
    expect(screen.queryByTestId("waiting-plan")).toBeNull();
    expect(host.calls.some((c) => c.path.includes("schema/plan"))).toBe(false);
  });
});
