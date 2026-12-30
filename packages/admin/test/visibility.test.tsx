// M20-D, who may read an entry in the admin: the words for visibilities (model/visibility), and the editor's panel against
// the fake host: what it inherits and from where, a narrowing applied after its dry run, a widening confirmed with the dry
// run's token after naming the pages it opens up, and read-only without content.visibility. The core decides; these
// check what the admin sends and how it shows what comes back.
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { useMemo } from "react";
import { useI18n, type I18n } from "../src/i18n/i18n.js";
import { readForm } from "../src/model/form.js";
import { choiceOf, fieldVisibilityLabel, isPublic, namesLabel, namesOf, ownRequirements, requirementsLabel, sameNames, whoLabel } from "../src/model/visibility.js";
import { VisibilityPanel, inherited } from "../src/editor/VisibilityPanel.js";
import { FakeAdmin, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { changesetHost, changesets, ids, manifest, visibilityHost, visibilityIds } from "../testing/fixtures.js";
import { fakeHost, renderAt, type Call, type Json } from "./harness.js";

afterEach(() => cleanup());

const BASE = "/api/authoring/v1";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const dryRun = (call: Call) => new URL(call.path, "https://cms.example.com").searchParams.get("dryRun") === "true";

const words: Pick<I18n, "t" | "list" | "listOr"> = {
  t: ((key: string, args?: { [key: string]: string | number }) => (args ? `${key}(${Object.values(args).join(",")})` : key)) as I18n["t"],
  list: (items) => items.join(" and "),
  listOr: (items) => items.join(" or "),
};

describe("visibility in words", () => {
  const model = readForm(manifest as Parameters<typeof readForm>[0], "en");

  it("reads the model's groups with their labels, translated where the manifest has it", () => {
    expect(model.groups?.map((g) => [g.key, g.label])).toEqual([
      ["members", "Members"],
      ["staff", "Staff"],
    ]);
    expect(readForm(manifest as Parameters<typeof readForm>[0], "nb").groups?.map((g) => g.label)).toEqual(["Medlemmer", "Ansatte"]);
  });

  it("names own visibilities and requirements", () => {
    expect(isPublic(null)).toBe(true);
    expect(isPublic(["public"])).toBe(true);
    expect(isPublic(["members"])).toBe(false);
    expect(namesLabel(["members", "staff"], model, words)).toBe("Members or Staff");
    expect(requirementsLabel([["members", "staff"], ["signedIn"]], model, words)).toBe("Members or Staff and visibility.signedIn");
    expect(whoLabel([], model, words)).toBe("visibility.who.everyone");
    expect(whoLabel([["signedIn"]], model, words)).toBe("visibility.who.signedIn");
    expect(fieldVisibilityLabel(["nobody"], model, words)).toBe("visibility.field.nobody");
    expect(fieldVisibilityLabel(["members"], model, words)).toBe("visibility.field.only(Members)");
  });

  it("turns choices into what entries.setVisibility takes, and back", () => {
    expect(namesOf(choiceOf(["members", "staff"]))).toEqual(["members", "staff"]);
    expect(namesOf(choiceOf(["signedIn"]))).toEqual(["signedIn"]);
    expect(namesOf(choiceOf(null))).toEqual(["public"]);
    expect(sameNames(["staff", "members"], ["members", "staff"])).toBe(true);
    expect(sameNames(null, ["public"])).toBe(true);
  });

  it("names what a page inherits once, at the nearest page that sets it", () => {
    const from = inherited(
      [
        { id: "a", type: "landingPage", title: "Inner", url: "/members/inner", visibility: ["members"] },
        { id: "b", type: "landingPage", title: "Outer", url: "/members", visibility: ["members"] },
        { id: "c", type: "landingPage", title: "Home", url: "/", visibility: ["public"] },
      ],
      model,
    );
    expect(from.map((f) => [f.requirement, f.from.url])).toEqual([[["members"], "/members/inner"]]);
  });

  it("adds an asset's type minimum to its own visibility", () => {
    const withMinimum = readForm({ types: [{ key: "file", kind: "asset", name: "File", label: "File", visibility: ["signedIn"], fields: [] }], objects: [], enums: [], labels: {} }, "en");
    expect(ownRequirements(["members"], "file", withMinimum)).toEqual([["members"], ["signedIn"]]);
    expect(ownRequirements(null, "file", withMinimum)).toEqual([["signedIn"]]);
  });
});

function Panel({ changeset = null }: { changeset?: string | null }) {
  const i18n = useI18n();
  const model = useMemo(() => readForm(manifest as Parameters<typeof readForm>[0], i18n.lang), [i18n.lang]);
  const changed = changeset !== null;
  return (
    <VisibilityPanel
      sys={{
        site: "main",
        visibility: changed ? ["members", "staff"] : ["public"],
        effectiveVisibility: [["members"]],
        visibilityChanged: changed,
        version: "v1",
        revision: 2,
        status: "published",
        title: "Reading circle",
        url: "/members/reading-circle",
        createdAt: "2026-11-01T08:00:00Z",
        updatedAt: "2026-11-29T09:00:00Z",
        publishedAt: "2026-11-02T08:00:00Z",
        firstPublishedAt: "2026-11-02T08:00:00Z",
        parent: visibilityIds.section,
      }}
      target={{ entry: visibilityIds.page, locale: "en", changeset }}
      model={model}
      type={model.types.get("landingPage")!}
      onChanged={(message) => document.body.setAttribute("data-announced", message)}
    />
  );
}

function renderPanel(options: { changeset?: string | null; readOnly?: boolean } = {}) {
  const host = fakeHost(visibilityHost({ changeset: options.changeset ?? null, ...(options.readOnly ? { readOnly: true } : {}) }));
  render(
    <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
      <Panel changeset={options.changeset ?? null} />
    </FakeAdmin>,
  );
  return host;
}

const setCalls = (host: ReturnType<typeof fakeHost>) => host.calls.filter((c) => pathOf(c) === `${BASE}/entries/${visibilityIds.page}/visibility`);

describe("the editor's visibility panel", () => {
  it("shows its own visibility, what it inherits and from where, and who reads it", async () => {
    renderPanel();
    expect((await screen.findByTestId("visibility-own")).textContent).toBe("Everyone");
    await waitFor(() => expect(screen.getByTestId("visibility-inherits").textContent).toBe("Members, from /members"));
    expect(screen.getByTestId("visibility-readers").textContent).toBe("Members");
    expect(screen.queryByTestId("visibility-changed")).toBeNull();
  });

  it("marks a change its changeset records", async () => {
    renderPanel({ changeset: changesets.april });
    expect((await screen.findByTestId("visibility-changed")).textContent).toBe("Changed in this changeset");
    expect(screen.getByTestId("visibility-own").textContent).toBe("Members or Staff");
  });

  it("applies a narrowing after its dry run, without asking", async () => {
    const host = renderPanel();
    fireEvent.click(await screen.findByTestId("visibility-change"));
    const dialog = await screen.findByTestId("visibility-dialog");
    fireEvent.click(within(dialog).getByRole("radio", { name: /Members of some groups/ }));
    fireEvent.click(within(dialog).getByRole("checkbox", { name: /Staff/ }));
    fireEvent.click(within(dialog).getByTestId("visibility-save"));
    await waitFor(() => expect(setCalls(host).length).toBe(2));
    const [dry, real] = setCalls(host);
    expect(dryRun(dry!)).toBe(true);
    expect(dry!.body).toEqual({ visibility: ["staff"], target: "shared" });
    expect(dryRun(real!)).toBe(false);
    await waitFor(() => expect(document.body.getAttribute("data-announced")).toBe("Saved: Staff."));
  });

  it("asks before a widening, naming how many pages become readable by whom, and confirms with the dry run's token", async () => {
    const host = renderPanel({ changeset: changesets.april });
    fireEvent.click(await screen.findByTestId("visibility-change"));
    const dialog = await screen.findByTestId("visibility-dialog");
    fireEvent.click(within(dialog).getByRole("radio", { name: /Everyone/ }));
    fireEvent.click(within(dialog).getByTestId("visibility-save"));
    const confirm = await screen.findByTestId("visibility-confirm");
    expect(screen.getByRole("alertdialog").textContent).toContain("This makes 14 pages readable by everyone.");
    expect(setCalls(host).length).toBe(1);
    expect(setCalls(host)[0]!.body).toEqual({ visibility: ["public"], changeset: changesets.april });
    fireEvent.click(confirm);
    await waitFor(() => expect(setCalls(host).length).toBe(2));
    expect(setCalls(host)[1]!.confirmToken).toBe("ct_visibility");
  });

  describe("when the changeset is sent with the dialog open", () => {
    /** The changeset is open until `send`, and never has the page: after that a change would go to the shared draft, on the site at once. */
    const openInChangeset = async (choice: RegExp) => {
      const sent = { now: false };
      const base = visibilityHost({ changeset: changesets.april });
      const host = fakeHost(async (call) => {
        if (pathOf(call) !== `${BASE}/changesets/${changesets.april}`) return base(call);
        const answer = await base(call);
        const body = answer!.body as { [key: string]: Json };
        return { ...answer!, body: { ...body, state: sent.now ? "in_review" : "open", entries: [], review: null } as Json };
      });
      render(
        <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
          <Panel changeset={changesets.april} />
        </FakeAdmin>,
      );
      fireEvent.click(await screen.findByTestId("visibility-change"));
      const dialog = await screen.findByTestId("visibility-dialog");
      fireEvent.click(within(dialog).getByRole("radio", { name: choice }));
      return { host, send: () => void (sent.now = true), save: () => fireEvent.click(screen.getByTestId("visibility-save")) };
    };
    const real = (host: ReturnType<typeof fakeHost>) => setCalls(host).filter((c) => !dryRun(c));

    it("changes nothing on the site before the person says so again, for a narrowing", async () => {
      const { host, send, save } = await openInChangeset(/Signed-in/);
      send();
      save();
      expect((await screen.findByTestId("visibility-moved")).textContent).toContain("on the site at once");
      expect(setCalls(host)).toEqual([]);
      save();
      await waitFor(() => expect(real(host).map((c) => c.body)).toEqual([{ visibility: ["signedIn"], target: "shared" }]));
    });

    it("asks again for a widening it had asked about, for where the change goes now", async () => {
      const { host, send, save } = await openInChangeset(/Everyone/);
      save();
      const confirm = await screen.findByTestId("visibility-confirm");
      send();
      fireEvent.click(confirm);
      await screen.findByTestId("visibility-moved");
      expect(real(host)).toEqual([]);
      save();
      expect((await screen.findByRole("alertdialog")).textContent).toContain("It applies on the site at once.");
      expect(real(host)).toEqual([]);
      fireEvent.click(screen.getByTestId("visibility-confirm"));
      await waitFor(() => expect(real(host).map((c) => c.body)).toEqual([{ visibility: ["public"], target: "shared" }]));
    });
  });

  it("is read-only without content.visibility", async () => {
    renderPanel({ readOnly: true });
    expect((await screen.findByTestId("visibility-readonly")).textContent).toContain("permission");
    expect(screen.queryByTestId("visibility-change")).toBeNull();
  });
});

describe("the changeset review's visibility row", () => {
  // M20's verification fixes: a move under a more public parent widens without changing the page's own visibility, and
  // the diff reports it as a visibility change whose own visibility stays the same.
  it("says a move changes who may read the page, highlighted when it opens pages up", async () => {
    const base = changesetHost(changesets.april);
    const host = fakeHost(async (call) => {
      const answer = await base(call);
      if (pathOf(call) !== `${BASE}/changesets/${changesets.april}/diff` || !answer) return answer;
      const body = answer.body as { entries: { entry: string; changes: Json[]; visibility?: Json }[] };
      const entries = body.entries.map((e) =>
        e.entry === ids.board
          ? { ...e, changes: [{ kind: "move", locale: null }], visibility: { before: ["public"], after: ["public"], widens: true, pages: [{ entry: ids.board, before: [["members"]], after: [], widens: true }], count: 2 } }
          : e,
      );
      return { ...answer, body: { ...body, entries } as Json };
    });
    renderAt(`/admin/changesets/${changesets.april}?entry=${ids.board}`, host);
    const row = await screen.findByTestId("review-visibility");
    expect(row.textContent).toContain("Its new place changes who may read it");
    expect(row.textContent).not.toContain("→");
    expect(row.hasAttribute("data-widens")).toBe(true);
    expect(row.textContent).toContain("Makes 2 pages readable by");
  });
});
