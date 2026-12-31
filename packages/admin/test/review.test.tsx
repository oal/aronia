import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { focusManager } from "@tanstack/react-query";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { errorHint, errorText, explainProblem } from "../src/api.js";
import { createI18n } from "../src/i18n/i18n.js";
import { saveIntent, takeIntent } from "../src/pages/ChangesetReview.js";
import { INTENT_LIFETIME_MS } from "../src/model/intents.js";
import { stepUpWithResume } from "../src/stepUp.js";
import type { SignedIn } from "../testing/fakeHost.js";
import { accessOf, fakeHost, problem, renderAt, type Call, type Json } from "./harness.js";

// Wide enough for the panel beside the page.
beforeEach(() => (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1440, height: 900 }));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const OLA = "ola@example.com";
const AUTHOR = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e02";
const p = (text: string): Json => ({ type: "paragraph", content: [{ type: "text", text }] });
const doc = (...content: Json[]): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content });

function review(state: string, hash: string, approved = false, extra: { [key: string]: Json } = {}): { [key: string]: Json } {
  return {
    requested: { by: { kind: "user", id: "kari@example.com", client: "claude" }, at: "2026-11-29T09:00:00Z", contentHash: hash, comment: "Please check" },
    approvals: [],
    rejected: null,
    approved,
    approvalStale: false,
    approvalPath: `/admin/changesets/${ID}`,
    history: [{ kind: "requested", by: { kind: "user", id: "kari@example.com", client: "claude" }, at: "2026-11-29T09:00:00Z", contentHash: hash, method: null, comment: "Please check" }],
    authors: [{ kind: "user", id: "kari@example.com", agent: true, firstAt: "2026-11-29T08:00:00Z" }],
    ...extra,
  };
}

function host(options: { state?: string; hash?: string; approve?: (call: Call) => { status: number; body: Json }; access?: { [key: string]: Json }; validate?: Json; author?: (call: Call) => { status: number; body: Json } | undefined; missing?: boolean; mayRename?: boolean | null; entry?: (call: Call) => { status: number; body: Json } | undefined } = {}, signedIn: SignedIn = {}) {
  let state = options.state ?? "in_review";
  let hash = options.hash ?? "sha256:one";
  const fake = fakeHost((call) => {
    const path = call.path.split("?")[0];
    const entry = options.entry?.(call);
    if (entry) return entry;
    if (path === "/api/authoring/v1/access" && options.access) return { status: 200, body: accessOf(options.access) };
    if (path === `/api/authoring/v1/changesets/${ID}`) {
      if (options.missing) return problem(404, "not_found", "changeset", "There is no changeset.", "");
      return { status: 200, body: { id: ID, title: "Spring campaign", description: null, kind: "agent", state, contentHash: hash, version: 3, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "kari@example.com", client: null, name: null }, entries: [], review: review(state, hash, state === "approved"), ...(options.mayRename === undefined ? {} : { mayRename: options.mayRename }) } };
    }
    if (path === `/api/authoring/v1/changesets/${ID}/diff`) {
      return {
        status: 200,
        body: {
          changeset: ID,
          contentHash: hash,
          state,
          review: review(state, hash, state === "approved"),
          total: 1,
          next: null,
          entries: [
            {
              entry: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e03",
              type: "article",
              title: "Hello world",
              created: false,
              parts: [
                {
                  locale: "en",
                  changes: [
                    { path: "body", before: doc(p("Kept"), p("Old sentence")), after: doc(p("Kept"), p("New sentence")) },
                    { path: "author", before: null, after: { id: AUTHOR, type: "author" } },
                  ],
                  conflicts: [],
                },
              ],
              changes: [{ kind: "move", locale: null }],
            },
          ],
        },
      };
    }
    if (path === `/api/authoring/v1/changesets/${ID}/validate`) return { status: 200, body: options.validate ?? { valid: true, problem: null, contentHash: hash, problems: [], problemCount: 0 } };
    if (path === "/api/authoring/v1/schema") {
      return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: { types: [{ key: "article", name: "Article", fields: [{ key: "body", kind: "richText" }, { key: "author", kind: "ref" }] }] } } };
    }
    if (path === `/api/authoring/v1/entries/${AUTHOR}`) return options.author?.(call) ?? { status: 200, body: { id: AUTHOR, type: "author", locale: null, sys: { title: "Ada Lovelace" }, fields: {} } };
    if (path === `/api/authoring/v1/changesets/${ID}/approve`) {
      const answer = options.approve?.(call) ?? { status: 200, body: { id: ID, state: "approved" } };
      if (answer.status === 200) state = "approved";
      return answer;
    }
    if (path === `/api/authoring/v1/changesets/${ID}/reject`) {
      state = "open";
      return { status: 200, body: { id: ID, state: "open" } };
    }
    return undefined;
  }, signedIn);
  return Object.assign(fake, { setHash: (next: string) => (hash = next) });
}

/** Opens the bar's Approve, once it may be pressed; `submit` sends it from its dialog. */
async function openApprove() {
  const button = await screen.findByTestId("compare-approve");
  await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(button);
  return screen.findByTestId<HTMLButtonElement>("compare-approve-submit");
}
async function approve() {
  const submit = await openApprove();
  await waitFor(() => expect(submit.disabled).toBe(false));
  fireEvent.click(submit);
}

describe("the changeset review page", () => {
  it("renders the diff: rich text edited in place word by word, references by title, structural changes", async () => {
    const fake = host();
    renderAt(`/admin/changesets/${ID}`, fake);
    expect(await screen.findByRole("heading", { level: 1, name: "Spring campaign" })).toBeTruthy();
    const body = await waitFor(() => {
      const found = document.querySelector('[data-field="body"]');
      if (!found) throw new Error("no body diff yet");
      return found as HTMLElement;
    });
    // One sentence edited in place, word by word; the kept paragraph collapsed.
    expect(body.querySelector(".block-edited del")?.textContent).toBe("Old");
    expect(body.querySelector(".block-edited ins")?.textContent).toBe("New");
    expect(body.querySelector(".block-edited")?.textContent).toBe("OldNew sentence");
    expect(within(body).getByText("… 1 paragraph unchanged")).toBeTruthy();
    expect(await screen.findByText("Ada Lovelace")).toBeTruthy();
    expect(screen.getAllByText("Moved in the tree").length).toBeGreaterThan(0);
    expect(screen.getByText("No problems found.")).toBeTruthy();
    expect(screen.getByText(/Written by kari@example.com \(through an agent\)/)).toBeTruthy();
    // Every call carried the session-bound token.
    expect(fake.calls.filter((c) => c.path.startsWith("/api/")).every((c) => c.authorization === "Bearer aro_1")).toBe(true);
  });

  it("shows the normal not-found page for a request that isn't there for the person", async () => {
    renderAt(`/admin/changesets/${ID}`, host({ missing: true }));
    expect(await screen.findByRole("heading", { name: "Page not found" })).toBeTruthy();
  });

  it("hides Edit when the core says the limited grant may not rename it, whatever access.mine says", async () => {
    renderAt(`/admin/changesets/${ID}`, host({ state: "open", mayRename: false }));
    expect(await screen.findByRole("heading", { level: 1, name: "Spring campaign" })).toBeTruthy();
    expect(screen.queryByTestId("manage-edit")).toBeNull();
    if (screen.queryByTestId("review-more") !== null) fireEvent.click(screen.getByTestId("review-more"));
    expect(screen.queryByTestId("manage-edit")).toBeNull();
  });

  it("names an entry only the changeset has", async () => {
    const inside = (call: Call) => new URL(call.path, "http://localhost").searchParams.get("changeset") === ID;
    renderAt(`/admin/changesets/${ID}`, host({ author: (call) => (inside(call) ? undefined : problem(404, "not_found", "entry", "There is no such entry.", "")) }));
    expect(await screen.findByText("Ada Lovelace")).toBeTruthy();
    expect(screen.queryByText(/an entry you can't read/)).toBeNull();
  });

  it("lists every problem grouped by entry, each linked to the entry", async () => {
    const first = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e03";
    const second = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e04";
    const problem = (reason: Json, detail: string, pointer: string, message: string, entry: string): Json => ({
      type: "about:blank",
      title: "The entry can't be published",
      status: 422,
      code: "validation",
      reason,
      detail,
      hint: "Fix it, then check again.",
      errors: [{ pointer, code: reason, message, entry, locale: "en" }],
    });
    const validation: Json = {
      valid: false,
      contentHash: "sha256:one",
      problem: problem("requiredMissing", "Heading is required.", "/fields/heading", "'heading' is required to publish", first),
      problems: [
        { entry: first, problem: problem("requiredMissing", "Heading is required.", "/fields/heading", "'heading' is required to publish", first) },
        { entry: first, problem: problem("fieldInvalid", "Summary is too long.", "/fields/summary", "'summary' is too long", first) },
        { entry: second, problem: problem("requiredMissing", "Slug is required.", "/fields/slug", "'slug' is required to publish", second) },
      ],
      problemCount: 4,
    };
    const fake = host({ validate: validation });
    renderAt(`/admin/changesets/${ID}`, fake);
    const list = await screen.findByTestId("validation-problems");
    expect(list.querySelectorAll("li[data-entry]").length).toBe(2);
    const firstLink = within(list).getByRole("link", { name: "Hello world" });
    expect(firstLink.getAttribute("href")).toBe(`/admin/entries/${first}?changeset=${ID}`);
    expect(within(list).getByRole("link", { name: second }).getAttribute("href")).toBe(`/admin/entries/${second}?changeset=${ID}`);
    expect(within(list).getByText("“Heading” must be filled in before this can be published.")).toBeTruthy();
    expect(within(list).getByText("“Summary” is too long")).toBeTruthy();
    expect(within(list).getByText("“Slug” must be filled in before this can be published.")).toBeTruthy();
    expect(screen.getByText("4 problems in all; showing the first 3.")).toBeTruthy();
  });

  it("names what won't show on the site beside what can publish as it is", async () => {
    const picture = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e99";
    const validation: Json = { valid: true, contentHash: "sha256:one", problem: null, problems: [], problemCount: 0, warnings: [{ code: "refNotLive", path: "/fields/hero", message: "It won't be live.", entry: picture, target: picture, locales: ["en"], count: null, entries: null }] };
    // Not in the changeset, so it has a title only in the shared draft.
    const entry = (call: Call) =>
      call.path.includes(`/entries/${picture}`) ? { status: 200, body: { id: picture, type: "image", locale: "en", sys: { title: call.path.includes("changeset=") ? null : "cairn.png", url: null, parent: null }, fields: {} } } : undefined;
    const fake = host({ validate: validation, entry });
    renderAt(`/admin/changesets/${ID}`, fake);
    const notice = await screen.findByTestId("not-live");
    await waitFor(() => expect(notice.textContent).toContain("cairn.png"));
    expect(screen.queryByText("No problems found.")).toBeNull();
    expect(notice.textContent).toContain("This won't show on the site");
    expect(notice.textContent).toContain("Add it to this request, or publish it first.");
  });

  it("lists the pages of a loop as links, in the page's words, wherever a refusal names them", async () => {
    const [c, d] = ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e03", "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e04"];
    const refused: Json = {
      title: "The changeset's moves make a loop of pages",
      code: "validation",
      reason: "treeCycle",
      detail: `The request puts '${c}' under '${d}'`,
      hint: "In the changeset, move one of these pages out of the loop.",
      errors: [{ pointer: "/parent", code: "treeCycle", message: "The parent is in the page's subtree", entry: c }],
      extensions: { pages: [{ entry: c, type: "landingPage", title: "Page c" }, { entry: d, type: "landingPage", title: null }], acrossLayers: true },
    };
    const validation = { valid: false, contentHash: "sha256:one", problem: refused, problems: [{ entry: c, problem: refused }], problemCount: 1 };
    renderAt(`/admin/changesets/${ID}`, host({ validate: validation }));
    const list = await screen.findByTestId("validation-problems");
    const pages = within(within(list).getByTestId("cycle-pages"));
    expect(pages.getByRole("link", { name: "Page c" }).getAttribute("href")).toBe(`/admin/entries/${c}?changeset=${ID}`);
    expect(pages.getByRole("link", { name: "Untitled" }).getAttribute("href")).toBe(`/admin/entries/${d}?changeset=${ID}`);
    expect(within(list).getByText("Circular page hierarchy")).toBeTruthy();
    expect(within(list).getByText(/^In this request, move one of them/)).toBeTruthy();
    expect(list.textContent).not.toContain("/parent");
    expect(list.textContent).not.toContain("The request puts");
    cleanup();

    // An older host that sends only the first problem.
    renderAt(`/admin/changesets/${ID}`, host({ validate: { valid: false, contentHash: "sha256:one", problem: refused } }));
    expect(within(await screen.findByTestId("cycle-pages")).getAllByRole("link").length).toBe(2);
  });

  it("links a refused approval's pages in the changeset", async () => {
    const page = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e03";
    const loop = () => problem(422, "validation", "treeCycle", "The changeset's moves make a loop of pages", "Move one out.", { pages: [{ entry: page, type: "landingPage", title: "Page c" }], acrossLayers: true });
    renderAt(`/admin/changesets/${ID}`, host({ approve: loop }));
    await approve();
    expect((await screen.findByRole("link", { name: "Page c" })).getAttribute("href")).toBe(`/admin/entries/${page}?changeset=${ID}`);
  });

  it("shows a publish check's title in the UI language, and the English message otherwise", () => {
    const check = { code: "checkFailed", message: "The bio has a forbidden word", title: { en: "The bio has a forbidden word", nb: "Bioen har et forbudt ord" } };
    expect(errorText(check, createI18n("en"))).toBe("The bio has a forbidden word");
    expect(errorText(check, createI18n("nb"))).toBe("Bioen har et forbudt ord");
    expect(errorText({ code: "checkFailed", message: "The English message" }, createI18n("nb"))).toBe("The English message");
    expect(errorText({ ...check, code: "addressReserved" }, createI18n("nb"))).toBe("Denne adressen tilhører CMS-et eller nettstedet selv. Velg en annen.");
    expect(errorHint({ hint: "Rewrite the bio." })).toBe("Rewrite the bio.");
    expect(errorHint({ hint: "One line\nTwo lines" })).toBe("One line\nTwo lines");
    expect(errorHint({ hint: "One\nTwo\nThree" })).toBeNull();
    expect(errorHint({})).toBeNull();
  });

  it("tells a move under the page's own pages from a loop a request makes", () => {
    const i18n = { t: (key: string) => key } as unknown as Parameters<typeof explainProblem>[2];
    const pages = [{ entry: "a", title: "A" }];
    expect(explainProblem("treeCycle", { pages }, i18n)?.hint).toBe("reason.treeCycle.hint");
    expect(explainProblem("treeCycle", { pages, acrossLayers: true }, i18n)?.hint).toBe("reason.treeCycle.loop.hint");
    // A host that names no pages: its own words stand.
    expect(explainProblem("treeCycle", {}, i18n)).toBeNull();
  });

  it("approves with the content hash it showed, and reads the changeset again", async () => {
    const fake = host();
    renderAt(`/admin/changesets/${ID}`, fake);
    await approve();
    expect(await screen.findByText(/Approved\. This request is ready to publish/)).toBeTruthy();
    const call = fake.calls.find((c) => c.path.endsWith("/approve"))!;
    expect(call.body).toEqual({ contentHash: "sha256:one" });
    await waitFor(() => expect(screen.getByTestId("state").textContent).toBe("Approved"));
  });

  it("drops what the last decision said once the content changes", async () => {
    const fake = host();
    renderAt(`/admin/changesets/${ID}`, fake);
    await approve();
    expect(await screen.findByText(/Approved\. This request is ready to publish/)).toBeTruthy();
    // An agent writes again: the next read of the changeset brings other content.
    fake.setHash("sha256:two");
    focusManager.setFocused(false);
    focusManager.setFocused(true);
    await waitFor(() => expect(screen.queryByText(/Approved\. This request is ready to publish/)).toBeNull());
    focusManager.setFocused(undefined);
  });

  it("asked to step up, remembers what to approve in this tab and goes to the step-up page with only a nonce", async () => {
    const fake = host({ approve: () => problem(403, "refused", "stepUpRequired", "Approving needs a step-up.", "Confirm it's you.", { stepUp: `/auth/step-up?return=${encodeURIComponent(`/admin/changesets/${ID}`)}` }) });
    renderAt(`/admin/changesets/${ID}`, fake);
    const submit = await openApprove();
    fireEvent.change(await screen.findByLabelText(/Comment/), { target: { value: "Looks good" } });
    fireEvent.click(submit);
    await waitFor(() => expect(fake.navigated).toHaveLength(1));
    const stored = JSON.parse(sessionStorage.getItem("aronia:approve-intent")!) as { nonce: string; contentHash: string; comment: string; changeset: string };
    expect(stored).toMatchObject({ changeset: ID, contentHash: "sha256:one", comment: "Looks good" });
    expect(stored.nonce).toMatch(/^[0-9a-f]{32}$/);
    expect(fake.navigated[0]).toBe(`/auth/step-up?return=${encodeURIComponent(`/admin/changesets/${ID}?resume=${stored.nonce}`)}`);
    expect(fake.navigated[0]).not.toContain("sha256");
  });

  it("back from the step-up page, approves once what this tab asked to, if the content is still that", async () => {
    const fake = host();
    const intent = saveIntent(OLA, ID, "sha256:one", "Looks good");
    renderAt(`/admin/changesets/${ID}?resume=${intent.nonce}`, fake);
    expect(await screen.findByText(/Approved\. This request is ready to publish/)).toBeTruthy();
    const approvals = fake.calls.filter((c) => c.path.endsWith("/approve"));
    expect(approvals).toHaveLength(1);
    expect(approvals[0]!.body).toEqual({ contentHash: "sha256:one", comment: "Looks good" });
    expect(sessionStorage.getItem("aronia:approve-intent")).toBeNull();
  });

  it("back from the step-up page, approves nothing when the content changed meanwhile", async () => {
    const fake = host({ hash: "sha256:two" });
    const intent = saveIntent(OLA, ID, "sha256:one", "");
    renderAt(`/admin/changesets/${ID}?resume=${intent.nonce}`, fake);
    expect(await screen.findByText("Request modified during verification")).toBeTruthy();
    expect(fake.calls.filter((c) => c.path.endsWith("/approve"))).toHaveLength(0);
    // Approve waits until the person says they reviewed it as it is now.
    const submit = await openApprove();
    expect(submit.disabled).toBe(true);
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    fireEvent.click(await screen.findByRole("button", { name: "I've reviewed the latest changes" }));
    await approve();
    await waitFor(() => expect(fake.calls.filter((c) => c.path.endsWith("/approve"))).toHaveLength(1));
    expect(fake.calls.find((c) => c.path.endsWith("/approve"))!.body).toEqual({ contentHash: "sha256:two" });
  });

  it("does nothing for a link with an approval this browser never started", async () => {
    for (const link of [`?approve=${encodeURIComponent("sha256:one")}`, "?resume=0123456789abcdef0123456789abcdef"]) {
      const fake = host();
      renderAt(`/admin/changesets/${ID}${link}`, fake);
      expect(await screen.findByTestId("compare-approve")).toBeTruthy();
      await waitFor(() => expect(fake.calls.some((c) => c.path.endsWith("/validate"))).toBe(true));
      await new Promise((r) => setTimeout(r, 50));
      expect(fake.calls.filter((c) => c.path.endsWith("/approve"))).toHaveLength(0);
      expect(screen.queryByText(/Approved\. This request is ready to publish/)).toBeNull();
      cleanup();
    }
  });

  it("does nothing for another tab's nonce, another changeset's intent, or a stale one", async () => {
    const other = saveIntent(OLA, "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9eff", "sha256:one", "");
    const fake = host();
    renderAt(`/admin/changesets/${ID}?resume=${other.nonce}`, fake);
    expect(await screen.findByTestId("compare-approve")).toBeTruthy();
    expect((await screen.findByTestId("toast")).textContent).toContain("Nothing was done. Start again.");
    expect(fake.calls.filter((c) => c.path.endsWith("/approve"))).toHaveLength(0);

    const stale = saveIntent(OLA, ID, "sha256:one", "", Date.now() - INTENT_LIFETIME_MS - 1);
    expect(takeIntent(OLA, ID, stale.nonce)).toBeNull();
    const fresh = saveIntent(OLA, ID, "sha256:one", "");
    expect(takeIntent(OLA, ID, "f".repeat(32))).toBeNull();
    // Taking clears it: a nonce acts once.
    expect(takeIntent(OLA, ID, fresh.nonce)).toBeNull();
  });

  it("approves nothing for somebody else who signed in on the tab, and keeps it for nobody", async () => {
    const intent = saveIntent(OLA, ID, "sha256:one", "Looks good");
    const fake = host({}, { user: { id: "kari@example.com", name: "Kari Nordmann", email: "kari@example.com" } });
    renderAt(`/admin/changesets/${ID}?resume=${intent.nonce}`, fake);
    // An ordinary review: Approve is theirs to press, and the comment isn't filled in.
    await openApprove();
    await waitFor(() => expect(sessionStorage.getItem("aronia:approve-intent")).toBeNull());
    await new Promise((r) => setTimeout(r, 50));
    expect((screen.getByLabelText(/Comment/) as HTMLTextAreaElement).value).toBe("");
    expect(fake.calls.filter((c) => c.path.endsWith("/approve"))).toHaveLength(0);
  });

  it("keeps the hash the person opened: a refetch that brings other content needs a second look before Approve", async () => {
    // Someone edits it while the page is open: the approval is refused (contentChanged) and the page reads it again.
    let edited = false;
    const fake = host({
      approve: (call) => {
        if (!edited) {
          edited = true;
          fake.setHash("sha256:two");
          return problem(409, "conflict", "contentChanged", "The request changed.", "Review it again.");
        }
        return { status: 200, body: { id: ID, state: "approved", contentHash: (call.body as { contentHash: string }).contentHash } };
      },
    });
    renderAt(`/admin/changesets/${ID}`, fake);
    await approve();
    expect(await screen.findByTestId("changed-since")).toBeTruthy();
    expect(fake.calls.find((c) => c.path.endsWith("/approve"))!.body).toEqual({ contentHash: "sha256:one" });
    // The dialog says why it can't be approved, and has the way on itself.
    const submit = await openApprove();
    expect(submit.disabled).toBe(true);
    const dialog = screen.getByRole("dialog");
    expect(dialog.textContent).toContain("You can approve once you have said that you looked at them.");
    fireEvent.click(within(dialog).getByTestId("approve-reviewed"));
    await waitFor(() => expect(submit.disabled).toBe(false));
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(screen.queryByTestId("changed-since")).toBeNull();
    await approve();
    expect(await screen.findByText(/Approved\. This request is ready to publish/)).toBeTruthy();
    expect(fake.calls.filter((c) => c.path.endsWith("/approve")).map((c) => c.body)).toEqual([{ contentHash: "sha256:one" }, { contentHash: "sha256:two" }]);
  });

  it("shows a four-eyes refusal with its reason and hint", async () => {
    const fake = host({ approve: () => problem(403, "refused", "authorCannotApprove", "Four-eyes is on: you wrote to it.", "Ask a colleague who didn't write to it to approve.") });
    renderAt(`/admin/changesets/${ID}`, fake);
    await approve();
    const alert = await screen.findByText("You contributed to this request");
    expect(alert.closest("[role=alert]")?.getAttribute("data-reason")).toBe("authorCannotApprove");
    expect(screen.getByText("Ask a colleague who didn't write to it to approve.")).toBeTruthy();
  });

  it("sends it back with a comment", async () => {
    const fake = host();
    renderAt(`/admin/changesets/${ID}`, fake);
    const back = await screen.findByTestId<HTMLButtonElement>("compare-reject");
    await waitFor(() => expect(back.disabled).toBe(false));
    fireEvent.click(back);
    fireEvent.change(await screen.findByLabelText(/What needs to change/), { target: { value: "Wrong date" } });
    fireEvent.click(screen.getByTestId("compare-reject-submit"));
    expect(await screen.findByTestId("compare-done")).toBeTruthy();
    expect(fake.calls.find((c) => c.path.endsWith("/reject"))!.body).toEqual({ comment: "Wrong date", contentHash: expect.any(String) });
  });

  it("hides Approve and Send back from someone access.mine says can't approve, and says why", async () => {
    const fake = host({ access: { approve: false, operations: ["changesets.get", "changesets.list"] } });
    renderAt(`/admin/changesets/${ID}`, fake);
    expect(await screen.findByText(/waits for an editor to approve it. You can look through what was sent/)).toBeTruthy();
    expect(screen.queryByText(/permission/)).toBeNull();
    expect(screen.queryByRole("button", { name: "Approve" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Send back…" })).toBeNull();
    // The diff still shows.
    expect((await screen.findAllByText("Hello world")).length).toBeGreaterThan(0);
  });

  it("is shown in Norwegian for a person who chose it, the model's labels too", async () => {
    const fake = host({ access: { preferences: { language: "nb" } } });
    renderAt(`/admin/changesets/${ID}`, fake);
    expect((await screen.findByTestId("compare-approve")).textContent).toMatch(/^Godkjenn/);
    expect((await screen.findAllByText("Flyttet i treet")).length).toBeGreaterThan(0);
    expect(screen.getByTestId("state").textContent).toBe("Til gjennomgang");
    expect(await screen.findByText("Ingen problemer funnet.")).toBeTruthy();
  });

  it("offers no approval for an open changeset nobody asked to review", async () => {
    renderAt(`/admin/changesets/${ID}`, host({ state: "open" }));
    expect((await screen.findByTestId("review-says")).textContent).toBe("Not sent for approval");
    expect(screen.queryByTestId("compare-approve")).toBeNull();
    expect(screen.queryByTestId("compare-reject")).toBeNull();
  });
});

describe("stepUpWithResume", () => {
  it("keeps the step-up page and adds only the nonce to where it returns", () => {
    expect(stepUpWithResume("/auth/step-up?return=%2Fadmin%2Fchangesets%2Fc1", "abc123", "https://cms.example.com")).toBe(
      "/auth/step-up?return=%2Fadmin%2Fchangesets%2Fc1%3Fresume%3Dabc123",
    );
  });
});
