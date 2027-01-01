// The Forms section (docs/spec/13-admin.md#forms) against the fake host: when it is there at all, the forms and their
// counts, who may open an inbox, export or change recipients, the inbox rows that say who and what, reading a
// submission safely, handling with Undo and the next one opening, deleting through the dry run, spam, recipients and
// the note on deleting a form.
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi, onTestFinished } from "vitest";
import { FakeAdmin, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { libraryHost } from "../testing/fixtures.js";
import { formIds, formsHost, submissionIds, type FormsOptions } from "../testing/formsFixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { EntryActionDialog } from "../src/pages/content/EntryActions.js";
import { createI18n } from "../src/i18n/i18n.js";
import { deletesSoon, neighbourOf, recipientLines, shortTime, summaryOfRow, unhandledFirst } from "../src/model/forms.js";
import { axeViolations, fakeHost, renderAt, sizeWindow, type Call, type FakeHost, type Handler } from "./harness.js";

const BASE = "/api/authoring/v1";

let width = 1200;
beforeEach(() => {
  width = 1200;
  sizeWindow();
  vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockImplementation(() => width);
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

const calls = (host: FakeHost, part: string) => host.calls.filter((c) => c.path === `${BASE}${part}` || c.path.startsWith(`${BASE}${part}?`));
const under = (host: FakeHost, part: string) => host.calls.filter((c) => c.path.startsWith(`${BASE}${part}`));
const queryOf = (call: { path: string }) => Object.fromEntries(new URL(call.path, "https://cms.example.com").searchParams);
const openPage = (path: string, options: FormsOptions = {}, around: (inner: Handler) => Handler = (inner) => inner) => {
  const host = fakeHost(around(formsHost(options)));
  return { host, ...renderAt(path, host) };
};
const rows = () => screen.queryAllByTestId("submission-row");
const rowOf = (id: string) => screen.getByTestId(`open-${id}`).closest("li")!;
const formRowOf = (id: string) => screen.getAllByTestId("form-row").find((el) => el.getAttribute("data-form") === id)!;
const today = (() => {
  const date = new Date();
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
})();

async function openInbox() {
  await screen.findByTestId("forms-submission-list");
  expect(rows().length).toBeGreaterThan(0);
}

/** Holds the first call matching `match` until released, then lets it run. */
function holdMatching(match: (call: Call) => boolean) {
  let release = () => {};
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  let holding = false;
  return {
    hold: () => {
      holding = true;
    },
    release: () => release(),
    around: (inner: Handler): Handler => async (call) => {
      if (holding && match(call)) {
        holding = false;
        await gate;
      }
      return inner(call);
    },
  };
}

const internalFailure: Handler = (call) =>
  call.method === "POST" && call.path.includes("/forms/") && call.path.includes("/submissions/")
    ? {
        status: 500,
        body: { type: "about:blank", title: "Something went wrong", status: 500, code: "internal", reason: "internal", detail: "The write failed.", hint: "Try again." },
      }
    : undefined;

describe("the model", () => {
  it("says a list's received time shortly, and when a submission is soon deleted", () => {
    const en = createI18n("en");
    const nb = createI18n("nb");
    const now = Date.parse("2026-12-31T12:00:00Z");
    // A day's text has its year outside the clock's own.
    vi.useFakeTimers({ now, toFake: ["Date"] });
    onTestFinished(() => void vi.useRealTimers());
    expect(shortTime("2026-12-31T11:59:40Z", en, now)).toBe("Just now");
    expect(shortTime("2026-12-31T11:55:00Z", en, now)).toBe("5 min ago");
    expect(shortTime("2026-12-31T09:00:00Z", en, now)).toBe("3 h ago");
    expect(shortTime("2026-12-30T15:00:00Z", en, now)).toBe("Yesterday");
    expect(shortTime("2026-12-29T15:00:00Z", en, now)).toBe("Dec 29");
    expect(shortTime("2026-12-30T15:00:00Z", nb, now)).toBe("I går");
    expect(deletesSoon("2027-01-03T12:00:00Z", now)).toBe(true);
    expect(deletesSoon("2027-01-04T12:00:01Z", now)).toBe(false);
    expect(en.t("forms.export")).toBe("Export CSV");
    expect(nb.t("forms.export")).toBe("Eksporter CSV");
    expect(en.t("forms.state.unhandled")).toBe("Unhandled");
    expect(nb.t("forms.state.unhandled")).toBe("Ubehandlet");
    expect(nb.t("forms.recipients.text")).toBe("Nye innsendinger sendes på e-post til disse adressene.");
    expect(nb.t("forms.answer.yes")).toBe("Ja");
  });

  it("finds the previous and next submission by position, even when it is not in the list", () => {
    const rows = [
      { id: "d", receivedAt: "2026-01-04T00:00:00Z" },
      { id: "c", receivedAt: "2026-01-03T00:00:00Z" },
      { id: "b", receivedAt: "2026-01-02T00:00:00Z" },
      { id: "a", receivedAt: "2026-01-01T00:00:00Z" },
    ];
    expect(neighbourOf(rows, rows[1]!, 1)?.id).toBe("b");
    expect(neighbourOf(rows, rows[1]!, -1)?.id).toBe("d");
    expect(neighbourOf(rows, rows[0]!, -1)).toBeNull();
    expect(neighbourOf(rows, rows[3]!, 1)).toBeNull();
    // Not in the list any more: the position between the rows still decides.
    expect(neighbourOf(rows, { id: "c", receivedAt: "2026-01-03T00:00:00Z" }, 1)?.id).toBe("b");
    expect(neighbourOf(rows, { id: "c", receivedAt: "2026-01-03T00:00:00Z" }, -1)?.id).toBe("d");
    expect(neighbourOf(rows, { id: "x", receivedAt: "2026-01-03T12:00:00Z" }, 1)?.id).toBe("c");
    expect(neighbourOf(rows, { id: "x", receivedAt: "2026-01-03T12:00:00Z" }, -1)?.id).toBe("d");
    expect(neighbourOf([], rows[0]!, 1)).toBeNull();
    // Same received time: newest first then id.
    const sameTime = [
      { id: "d", receivedAt: "2026-01-01T00:00:00Z" },
      { id: "b", receivedAt: "2026-01-01T00:00:00Z" },
    ];
    expect(neighbourOf(sameTime, { id: "c", receivedAt: "2026-01-01T00:00:00Z" }, 1)?.id).toBe("b");
    expect(neighbourOf(sameTime, { id: "c", receivedAt: "2026-01-01T00:00:00Z" }, -1)?.id).toBe("d");
    expect(recipientLines(" first@example.com\n\n second@example.com\n")).toEqual([
      { address: "first@example.com", line: 1 },
      { address: "second@example.com", line: 3 },
    ]);
    const en = createI18n("en");
    const nb = createI18n("nb");
    expect(en.t("forms.unhandledLabel", { count: 26 })).toBe("unhandled");
    expect(nb.t("forms.unhandledLabel", { count: 26 })).toBe("ubehandlede");
    expect(nb.t("forms.unhandledLabel", { count: 1 })).toBe("ubehandlet");
  });

  it("summarises a row from its stored summary and puts forms with something unhandled first", () => {
    expect(summaryOfRow({ summary: [{ label: "Name", text: "Ada" }, { label: "Email", text: "ada@example.com" }, { label: "Message", text: "Hello" }] })).toEqual({
      first: "Ada",
      rest: "ada@example.com · Hello",
    });
    expect(summaryOfRow({ summary: [] })).toEqual({ first: "", rest: "" });
    expect(unhandledFirst([{ unhandled: 0, id: "a" }, { unhandled: 2, id: "b" }, { unhandled: null, id: "c" }]).map((x) => x.id)).toEqual(["b", "a", "c"]);
  });
});

describe("whether Forms is there", () => {
  it("shows the Forms section only on a host with the forms package, and the compact forms list", async () => {
    const { host } = openPage("/forms");
    await screen.findByRole("heading", { level: 1, name: "Forms" });
    await screen.findByTestId("forms-list");
    expect(screen.getAllByRole("link", { name: "Forms" }).length).toBeGreaterThan(0);
    const contact = formRowOf(formIds.contact);
    const contactRow = within(contact);
    expect(contactRow.getByTestId("forms-unhandled").textContent).toContain("6 unhandled");
    expect(contactRow.getByTestId("forms-submissions").textContent).toContain("7 submissions");
    expect(contactRow.getByTestId("forms-spam").textContent).toContain("1 in spam");
    expect(contactRow.getByTestId(`form-open-${formIds.contact}`).getAttribute("href")).toBe(`/admin/forms/${formIds.contact}`);
    expect(contactRow.getByTestId(`form-edit-${formIds.contact}`).getAttribute("href")).toBe(`/admin/entries/${formIds.contact}`);
    // Only one site here: no site name on the row.
    expect(contact.textContent).not.toContain("Library");
    // Spam shows only when there is some.
    const volunteer = formRowOf(formIds.volunteer);
    expect(within(volunteer).queryByTestId("forms-spam")).toBeNull();
    expect(volunteer.textContent).toContain("1 unhandled");
    expect(volunteer.textContent).toContain("1 submission");
    // Deleted says Deleted, never Not published too, and has no Edit form.
    const deleted = formRowOf(formIds.deleted);
    expect(deleted.textContent).toContain("Deleted");
    expect(deleted.textContent).not.toContain("Not published");
    expect(within(deleted).queryByTestId(`form-edit-${formIds.deleted}`)).toBeNull();
    expect(await axeViolations()).toEqual([]);
    expect(calls(host, "/forms")[0]?.path).toBe(`${BASE}/forms`);
  });

  it("isn't on a host without the forms package, and nothing of it is asked", async () => {
    const host = fakeHost(libraryHost());
    renderAt("/", host);
    await screen.findByRole("tab", { name: "Today" });
    expect(screen.queryByRole("link", { name: "Forms" })).toBeNull();
    cleanup();
    renderAt("/forms", host);
    await screen.findByRole("heading", { name: "Page not found" });
    expect(calls(host, "/forms")).toEqual([]);
  });

  it("shows an empty list, a form with several sites, and the list's refusal", async () => {
    openPage("/forms", { empty: true });
    expect(await screen.findByText("No forms yet")).toBeTruthy();
    cleanup();
    openPage("/forms", { otherSite: true });
    await screen.findByTestId("forms-list");
    expect(formRowOf(formIds.contact).textContent).toContain("Library");
    expect(formRowOf(formIds.docs).textContent).toContain("docs");
    cleanup();
    openPage("/forms", { listFails: true });
    expect(await screen.findByText(/The forms couldn't be read/)).toBeTruthy();
  });
});

describe("who may read submissions", () => {
  it("keeps the forms and their numbers for someone without forms.readSubmissions, and says once why the inbox is closed", async () => {
    const { host } = openPage("/forms", { noPermission: true });
    await screen.findByTestId("forms-list");
    const contact = formRowOf(formIds.contact);
    expect(contact.textContent).toContain("6 unhandled");
    expect(contact.textContent).toContain("7 submissions");
    expect(contact.textContent).not.toContain("Inbox closed.");
    const note = screen.getByTestId("forms-closed-note");
    expect(note.textContent).toContain("You can see submission counts, but not read submissions. Ask an administrator for the forms.readSubmissions permission.");
    expect(screen.getAllByTestId("forms-closed-note")).toHaveLength(1);
    expect(screen.getByTestId(`form-open-${formIds.contact}`).tagName).toBe("DIV");
    expect(within(contact).getByTestId(`form-edit-${formIds.contact}`)).toBeTruthy();
    expect(under(host, "/forms/").filter((c) => c.path.includes("/submissions"))).toEqual([]);
    expect(await axeViolations()).toEqual([]);
    cleanup();

    const direct = openPage(`/forms/${formIds.contact}`, { noPermission: true });
    expect(await screen.findByTestId("forms-closed")).toBeTruthy();
    expect(screen.getByTestId("forms-closed-count").textContent).toBe("7 submissions · 1 in spam");
    expect(screen.getByRole("heading", { level: 1, name: "Contact us" })).toBeTruthy();
    expect(screen.queryByTestId("forms-submission-list")).toBeNull();
    expect(under(direct.host, `/forms/${formIds.contact}/submissions`)).toEqual([]);
  });

  it("shows only the site's forms to a grant limited to one site, and opens its inbox", async () => {
    openPage("/forms", { otherSite: true, siteLimited: true });
    await screen.findByTestId("forms-list");
    expect(screen.queryByText("Docs feedback")).toBeNull();
    expect(screen.getByText("Contact us")).toBeTruthy();
    cleanup();
    openPage("/forms", { otherSite: true });
    await screen.findByTestId("forms-list");
    expect(screen.getByText("Docs feedback")).toBeTruthy();
    cleanup();

    const { host } = openPage(`/forms/${formIds.contact}`, { otherSite: true, siteLimited: true });
    await openInbox();
    expect(rows()).toHaveLength(6);
    expect(under(host, `/forms/${formIds.contact}/submissions`)[0]?.path).toContain("/forms/");
  });

  it("keeps the form but hides its counts and whole-form actions for a grant limited to one language", async () => {
    openPage("/forms", { localeLimited: true });
    await screen.findByTestId("forms-list");
    const contact = formRowOf(formIds.contact);
    expect(contact.textContent).toContain("Submission counts aren't visible with your permissions.");
    expect(contact.textContent).not.toContain("unhandled");
    cleanup();

    const inbox = openPage(`/forms/${formIds.contact}`, { localeLimited: true });
    await openInbox();
    expect(screen.getByTestId("forms-locales-note").textContent).toContain("Exporting and managing recipients require full-form access.");
    expect(screen.queryByTestId("forms-export")).toBeNull();
    expect(screen.queryByTestId("forms-tab-recipients")).toBeNull();
    // Only the unhandled English ones: no Norwegian submission, no handled one, no spam.
    expect(rows()).toHaveLength(5);
    expect(screen.queryByTestId(`open-${submissionIds.norwegian}`)).toBeNull();
    expect(screen.queryByTestId(`open-${submissionIds.handled}`)).toBeNull();
    expect(under(inbox.host, `/forms/${formIds.contact}/submissions/export`)).toEqual([]);
    expect(under(inbox.host, `/forms/${formIds.contact}/recipients`)).toEqual([]);
    cleanup();

    const recipients = openPage(`/forms/${formIds.contact}/recipients`, { localeLimited: true });
    expect(await screen.findByTestId("forms-recipients-closed")).toBeTruthy();
    expect(under(recipients.host, `/forms/${formIds.contact}/recipients`)).toEqual([]);
  });
});

describe("the inbox", () => {
  it("opens on unhandled submissions newest first, like an email inbox, with the filters and pages", async () => {
    const { host, router } = openPage(`/forms/${formIds.contact}`);
    await openInbox();
    expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([
      submissionIds.latest,
      submissionIds.norwegian,
      submissionIds.markup,
      submissionIds.empty,
      submissionIds.soon,
      submissionIds.short,
    ]);
    expect(queryOf(under(host, `/forms/${formIds.contact}/submissions`)[0]!)).toMatchObject({ spam: "false", handled: "false" });
    // The filters carry no number of their own.
    for (const id of ["unhandled", "handled", "all"]) expect(screen.getByTestId(`forms-filter-${id}`).textContent).toBe(id.charAt(0).toUpperCase() + id.slice(1));
    expect(screen.getByTestId("forms-filter-unhandled").getAttribute("aria-pressed")).toBe("true");

    const latest = rowOf(submissionIds.latest);
    expect(within(latest).getByTestId("row-first").textContent).toBe("Ada Lovelace");
    expect(within(latest).getByTestId("row-first").className).toContain("forms-row-first-unhandled");
    expect(latest.querySelector(".forms-row-dot")).not.toBeNull();
    expect(within(latest).getByTestId("row-time").textContent).toContain("5 min ago");
    expect(within(latest).getByTestId("row-second").textContent).toContain("ada@example.com");
    expect(within(latest).getByTestId("row-second").textContent).toContain("Hello! Is the reading room open on Sunday?");
    expect(within(latest).getByTestId("row-second").textContent).toContain("English");
    expect(latest.textContent).not.toContain("#");
    expect(latest.textContent).not.toContain(submissionIds.latest);
    expect(latest.textContent).not.toContain("Unhandled");
    expect(within(latest).getByRole("button", { name: "Mark as handled: Ada Lovelace" })).toBeTruthy();
    expect(within(latest).queryByRole("button", { name: /Delete/ })).toBeNull();
    expect(within(latest).queryByRole("link")).toBeNull();

    // An answer with markup stays text in the row too.
    const markup = rowOf(submissionIds.markup);
    expect(within(markup).getByTestId("row-first").textContent).toBe("Grace <b>Hopper</b>");
    expect(markup.querySelector("b, img, script")).toBeNull();

    // No answer text: No text and the time; a submission close to its deletion says so.
    const empty = rowOf(submissionIds.empty);
    expect(within(empty).getByTestId("row-first").textContent).toBe("No text");
    expect(within(empty).getByTestId("row-time").textContent.length).toBeGreaterThan(0);
    expect(within(empty).getByTestId("row-second").textContent).toContain("Deletes in");
    expect(within(rowOf(submissionIds.latest)).getByTestId("row-second").textContent).not.toContain("Deletes");
    // The Norwegian submission says its language.
    expect(within(rowOf(submissionIds.norwegian)).getByTestId("row-second").textContent).toContain("Norwegian Bokmål");
    expect(await axeViolations()).toEqual([]);

    fireEvent.click(screen.getByTestId("forms-filter-handled"));
    await waitFor(() => expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.handled]));
    expect(router.state.location.search).toMatchObject({ show: "handled" });
    expect(queryOf(under(host, `/forms/${formIds.contact}/submissions`).at(-1)!)).toMatchObject({ spam: "false", handled: "true" });
    const handled = rowOf(submissionIds.handled);
    expect(within(handled).getByTestId("row-first").className).not.toContain("forms-row-first-unhandled");
    expect(handled.querySelector(".forms-row-dot")).toBeNull();
    expect(within(handled).getByTestId("row-second").textContent).toContain("Handled by Nora Berg");
    expect(within(handled).queryByRole("button", { name: /Mark as handled/ })).toBeNull();

    fireEvent.click(screen.getByTestId("forms-filter-all"));
    await waitFor(() => expect(rows()).toHaveLength(7));
    expect(queryOf(under(host, `/forms/${formIds.contact}/submissions`).at(-1)!)).not.toHaveProperty("handled");
    expect(screen.queryByTestId(`open-${submissionIds.spam}`)).toBeNull();
    cleanup();

    const paged = openPage(`/forms/${formIds.contact}`, { many: true });
    await openInbox();
    expect(rows()).toHaveLength(20);
    fireEvent.click(screen.getByTestId("forms-more"));
    await waitFor(() => expect(rows()).toHaveLength(26));
    expect(queryOf(under(paged.host, `/forms/${formIds.contact}/submissions`).at(-1)!)).toHaveProperty("cursor");
    cleanup();

    openPage(`/forms/${formIds.contact}?show=handled`);
    await openInbox();
    expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.handled]);
  });

  it("hides the language on a form with one language, and shows the deletion time only when it is three days away or less", async () => {
    openPage(`/forms/${formIds.volunteer}`);
    await openInbox();
    expect(rows()).toHaveLength(1);
    const row = rowOf(submissionIds.volunteer);
    expect(row.textContent).not.toContain("English");
    expect(row.textContent).not.toContain("Deletes");
  });

  it("shows an empty inbox for a form with no submissions", async () => {
    openPage(`/forms/${formIds.feedback}`);
    expect(await screen.findByRole("heading", { level: 1, name: "Feedback" })).toBeTruthy();
    expect(await screen.findByText("No unhandled submissions")).toBeTruthy();
    expect(screen.queryByTestId("forms-submission-list")).toBeNull();
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("0");
  });

  it("keeps a deleted form's submissions listed under the title it kept", async () => {
    openPage(`/forms/${formIds.deleted}`);
    await openInbox();
    expect(screen.getByRole("heading", { level: 1, name: "Old contact form" })).toBeTruthy();
    expect(screen.getByTestId("form-deleted-note").textContent).toContain("This form was deleted.");
    expect(screen.getByTestId("form-deleted-note").textContent).toContain("removed after the last one");
    expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.old]);
    expect(within(rowOf(submissionIds.old)).getByTestId("row-first").textContent).toBe("Old visitor");
    expect(screen.queryByTestId("forms-tab-recipients")).toBeNull();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.old}`));
    const detail = await screen.findByTestId("submission-detail");
    expect(await within(detail).findByText("Sent before the form was deleted.")).toBeTruthy();
  });

  it("opens one submission with answers first, safe text, facts after and no answer in the address or storage", async () => {
    const log = vi.spyOn(console, "log");
    const error = vi.spyOn(console, "error");
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    expect(await within(detail).findByRole("heading", { level: 2, name: "Ada Lovelace" })).toBeTruthy();
    expect(within(detail).getByTestId("submission-time").textContent).toContain("5 min ago");
    expect(within(detail).getByTestId("submission-previous")).toBeTruthy();
    expect(within(detail).getByTestId("submission-next")).toBeTruthy();
    expect(within(detail).queryByText("After sending")).toBeNull();
    expect(detail.textContent).not.toContain("Thank you for your message. We answer by email.");
    // Buttons, then the answers, then the facts.
    const html = detail.innerHTML;
    expect(html.indexOf('data-testid="submission-actions"')).toBeLessThan(html.indexOf('data-testid="submission-answers"'));
    expect(html.indexOf('data-testid="submission-answers"')).toBeLessThan(html.indexOf('data-testid="submission-facts"'));
    expect(within(detail).getByTestId("submission-answers").textContent).toContain("Hello! Is the reading room open on Sunday?");
    expect(within(detail).getByTestId("submission-answers").textContent).toContain("I agree to the terms");
    const facts = within(detail).getByTestId("submission-facts");
    expect(facts.textContent).toContain("Received");
    expect(facts.textContent).toContain("Language");
    expect(facts.textContent).toContain("Deletes");
    expect(facts.textContent).not.toContain("Not handled");
    expect(within(facts).getByTestId("submission-delete-at").textContent).toMatch(/in \d+ (day|days|week|weeks)/);
    expect(document.location.href).not.toContain("ada@example.com");
    expect(document.location.href).not.toContain("Ada");
    expect(JSON.stringify(localStorage)).not.toContain("ada@example.com");
    expect(JSON.stringify(sessionStorage)).not.toContain("ada@example.com");
    expect(log.mock.calls.flat().join(" ")).not.toContain("ada@example.com");
    expect(error.mock.calls.flat().join(" ")).not.toContain("ada@example.com");
    cleanup();

    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.markup}`));
    const markup = await screen.findByTestId("submission-detail");
    expect(await within(markup).findByRole("heading", { level: 2, name: "Grace <b>Hopper</b>" })).toBeTruthy();
    await waitFor(() => expect(markup.textContent).toContain("<img src=x onerror=alert(1)> <b>not bold</b> <script>alert(1)</script>"));
    expect(markup.querySelector("img, b, script")).toBeNull();
    expect(within(markup).queryAllByRole("link")).toEqual([]);
    expect(markup.textContent).toContain("https://example.com/info");
    expect(markup.textContent).toContain("Planning");
    cleanup();

    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId("forms-filter-handled"));
    fireEvent.click(await screen.findByTestId(`open-${submissionIds.handled}`));
    const handledDetail = await screen.findByTestId("submission-detail");
    expect((await within(handledDetail).findByTestId("submission-fact-handled-by")).textContent).toContain("Nora Berg");
    expect(within(handledDetail).getByTestId("submission-fact-handled-by").textContent).not.toContain("Not handled");
  });

  it("moves to the next submission with the buttons and the keyboard", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-previous");
    expect((within(detail).getByTestId("submission-previous") as HTMLButtonElement).disabled).toBe(true);
    expect((within(detail).getByTestId("submission-next") as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(within(detail).getByTestId("submission-next"));
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Ola Nordmann" });
    fireEvent.keyDown(window, { key: "ArrowRight" });
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Grace <b>Hopper</b>" });
    fireEvent.keyDown(window, { key: "ArrowLeft" });
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Ola Nordmann" });
  });

  it("handles a submission, opens the next one and offers Undo, keeping counts right without rereading the forms", async () => {
    const { host } = openPage(`/forms/${formIds.contact}`);
    await openInbox();
    expect(calls(host, "/forms").length).toBe(1);
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("6");
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    fireEvent.click(await within(detail).findByTestId("submission-handle"));
    const toast = await screen.findByTestId("toast");
    expect(toast.textContent).toContain("Marked as handled.");
    expect(under(host, `/forms/${formIds.contact}/submissions/handled`).at(-1)?.body).toEqual({
      submissions: [submissionIds.latest],
      handled: true,
    });
    // The next unhandled one opens, and the row leaves the unhandled list.
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Ola Nordmann" });
    await waitFor(() => expect(rows()).toHaveLength(5));
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("5");
    expect(calls(host, "/forms").length).toBe(1);

    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(rows()).toHaveLength(6));
    expect(under(host, `/forms/${formIds.contact}/submissions/handled`).at(-1)?.body).toMatchObject({ handled: false });
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("6");
    expect(calls(host, "/forms").length).toBe(1);
    await screen.findByText("Marked as unhandled.");

    // Handling from the row's icon works too, and All shows who handled it.
    fireEvent.click(within(rowOf(submissionIds.latest)).getByTestId(`handle-${submissionIds.latest}`));
    await waitFor(() => expect(rows()).toHaveLength(5));
    fireEvent.click(screen.getByTestId("forms-filter-all"));
    await waitFor(() => expect(rows()).toHaveLength(7));
    expect(rowOf(submissionIds.latest).textContent).toContain("Handled by Ola Nordmann");
    expect(calls(host, "/forms").length).toBe(1);

    // Back on the list, the count followed the change from the cache, with no new list call.
    fireEvent.click(screen.getAllByRole("link", { name: "Forms" })[0]!);
    await screen.findByTestId("forms-list");
    expect(formRowOf(formIds.contact).textContent).toContain("5 unhandled");
  });

  it("deletes through the dry run and its confirm token from the opened submission, says how many and moves focus", async () => {
    const { host } = openPage(`/forms/${formIds.contact}`);
    await openInbox();
    expect(calls(host, "/forms").length).toBe(1);
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    fireEvent.click(await within(detail).findByTestId("submission-delete"));
    const dialog = await screen.findByTestId("delete-submission-dialog");
    await within(dialog).findByText("Permanently deletes 1 submission. This can't be undone.");
    const dry = under(host, `/forms/${formIds.contact}/submissions/delete`).find((c) => c.path.includes("dryRun=true"));
    expect(dry?.body).toEqual({ submissions: [submissionIds.latest] });
    const confirm = within(dialog).getByTestId("delete-submission-confirm") as HTMLButtonElement;
    await waitFor(() => expect(confirm.disabled).toBe(false));
    fireEvent.click(confirm);
    await screen.findByText("Submission deleted.");
    await waitFor(() => expect(rows()).toHaveLength(5));
    const real = under(host, `/forms/${formIds.contact}/submissions/delete`).find((c) => !c.path.includes("dryRun=true"));
    expect(real?.confirmToken).toBe("ct_delete_1");
    expect(real?.body).toEqual({ submissions: [submissionIds.latest] });
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("5");
    expect(calls(host, "/forms").length).toBe(1);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId(`open-${submissionIds.norwegian}`)));
    expect(screen.queryByTestId("submission-detail")).toBeNull();
    expect(screen.queryByTestId("delete-submission-dialog")).toBeNull();
  });

  it("says clearly when a colleague handled or deleted a submission meanwhile, without a problem notice", async () => {
    const first = openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) =>
      call.method === "POST" && call.path.includes("/submissions/handled") && (call.body as { handled?: boolean })?.handled === true
        ? { status: 200, body: { form: formIds.contact, submissions: [], changed: 0 } }
        : inner(call),
    );
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    fireEvent.click(await within(detail).findByTestId("submission-handle"));
    await screen.findByText("Already marked as handled by someone else.");
    expect(document.querySelector(".notice-danger")).toBeNull();
    cleanup();

    const gone = openPage(`/forms/${formIds.contact}`, { submissionGone: true });
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    await waitFor(() => expect(screen.getByTestId("submission-gone")).toBeTruthy());
    expect(screen.getByTestId("submission-gone").textContent).toContain("This submission was already deleted");
    expect(document.querySelector(".notice-danger")).toBeNull();
    cleanup();

    let goneDeleted = false;
    const deleted = openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) => {
      if (call.method === "POST" && call.path.includes("/submissions/delete") && call.path.includes("dryRun=true")) {
        goneDeleted = true;
        return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "submission", detail: "There is no submission with that id.", hint: null } };
      }
      const answer = inner(call);
      if (goneDeleted && call.method === "GET" && call.path.includes("/submissions?") && answer && "body" in answer && answer.body && typeof answer.body === "object" && !Array.isArray(answer.body) && Array.isArray((answer.body as { items?: unknown }).items)) {
        const body = answer.body as { items: { id: string }[]; next: string | null };
        return { ...answer, body: { ...body, items: body.items.filter((row) => row.id !== submissionIds.latest) } };
      }
      return answer;
    });
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const toDelete = await screen.findByTestId("submission-detail");
    fireEvent.click(await within(toDelete).findByTestId("submission-delete"));
    await screen.findByText("Already deleted.");
    await waitFor(() => expect(rows()).toHaveLength(5));
    expect(screen.queryByTestId("submission-detail")).toBeNull();
    expect(document.querySelector(".notice-danger")).toBeNull();
  });

  it("lists spam in its own folder and moves a submission out of it with Not spam", async () => {
    const { host } = openPage(`/forms/${formIds.contact}/spam`);
    await openInbox();
    expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.spam]);
    expect(queryOf(under(host, `/forms/${formIds.contact}/submissions`)[0]!)).toMatchObject({ spam: "true" });
    expect(screen.getByTestId("forms-tab-spam-count").textContent).toBe("1");
    expect(calls(host, "/forms").length).toBe(1);
    expect(within(rowOf(submissionIds.spam)).getByRole("button", { name: "Not spam: Promo" })).toBeTruthy();
    fireEvent.click(screen.getByTestId(`not-spam-${submissionIds.spam}`));
    await screen.findByText("Moved out of spam.");
    await waitFor(() => expect(rows()).toHaveLength(0));
    expect(under(host, `/forms/${formIds.contact}/submissions/spam`).at(-1)?.body).toEqual({ submissions: [submissionIds.spam], spam: false });
    expect(screen.getByTestId("forms-tab-spam-count").textContent).toBe("0");
    expect(calls(host, "/forms").length).toBe(1);
    fireEvent.click(screen.getByTestId("forms-tab-inbox"));
    await openInbox();
    expect(rows()).toHaveLength(7);
    expect(screen.getByTestId(`open-${submissionIds.spam}`)).toBeTruthy();
  });

  it("exports the list as a CSV file through the session's own call", async () => {
    const created: Blob[] = [];
    const saved: string[] = [];
    vi.spyOn(URL, "createObjectURL").mockImplementation((blob) => {
      created.push(blob as Blob);
      return "blob:export";
    });
    vi.spyOn(URL, "revokeObjectURL").mockImplementation(() => {});
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      saved.push(this.download);
    });
    const { host } = openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId("forms-filter-handled"));
    await screen.findByTestId(`open-${submissionIds.handled}`);
    expect(screen.getByTestId("forms-export").textContent).toBe("Export CSV");
    fireEvent.click(screen.getByTestId("forms-export"));
    await screen.findByText("Export downloaded.");
    expect(under(host, `/forms/${formIds.contact}/submissions/export`).at(-1)?.path).toContain("spam=false");
    expect(saved).toEqual([`contact-us-${today}.csv`]);
    const csv = await created[0]!.text();
    expect(csv).toContain("Ada Lovelace");
    expect(csv).toContain("Kari Nilsen");
    cleanup();

    vi.restoreAllMocks();
    vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockImplementation(() => width);
    const spam = openPage(`/forms/${formIds.contact}/spam`);
    await openInbox();
    vi.spyOn(URL, "createObjectURL").mockReturnValue("blob:spam");
    vi.spyOn(URL, "revokeObjectURL").mockImplementation(() => {});
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    fireEvent.click(screen.getByTestId("forms-export"));
    await waitFor(() => expect(under(spam.host, `/forms/${formIds.contact}/submissions/export`).length).toBe(1));
    expect(under(spam.host, `/forms/${formIds.contact}/submissions/export`).at(-1)?.path).toContain("spam=true");
  });
});

describe("the inbox while people work", () => {
  it("a late handled answer does not replace the submission opened since", async () => {
    const gate = holdMatching((call) => call.method === "POST" && call.path.includes(`/forms/${formIds.contact}/submissions/handled`));
    openPage(`/forms/${formIds.contact}`, {}, gate.around);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-handle");
    gate.hold();
    fireEvent.click(within(detail).getByTestId("submission-handle"));
    fireEvent.click(screen.getByTestId(`open-${submissionIds.markup}`));
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Grace <b>Hopper</b>" });
    gate.release();
    await screen.findByText("Marked as handled.");
    await waitFor(() => expect(rows()).toHaveLength(5));
    expect(within(screen.getByTestId("submission-detail")).getByRole("heading", { level: 2 }).textContent).toBe("Grace <b>Hopper</b>");
  });

  it("a late handled answer does not move on when the filter changed meanwhile", async () => {
    const gate = holdMatching((call) => call.method === "POST" && call.path.includes(`/forms/${formIds.contact}/submissions/handled`));
    openPage(`/forms/${formIds.contact}`, {}, gate.around);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-handle");
    gate.hold();
    fireEvent.click(within(detail).getByTestId("submission-handle"));
    fireEvent.click(screen.getByTestId("forms-filter-all"));
    await waitFor(() => expect(screen.queryByTestId("submission-detail")).toBeNull());
    gate.release();
    await screen.findByText("Marked as handled.");
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(screen.queryByTestId("submission-detail")).toBeNull();
  });

  it("a late Not spam answer does not close or move focus from what the person opened since", async () => {
    const gate = holdMatching((call) => call.method === "POST" && call.path.includes(`/forms/${formIds.contact}/submissions/spam`));
    openPage(`/forms/${formIds.contact}/spam`, { twoSpam: true }, gate.around);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.spam}`));
    const first = await screen.findByTestId("submission-detail");
    await within(first).findByTestId("submission-not-spam");
    gate.hold();
    fireEvent.click(within(first).getByTestId("submission-not-spam"));
    fireEvent.click(screen.getByTestId(`open-${submissionIds.spam2}`));
    const second = await screen.findByTestId("submission-detail");
    await within(second).findByRole("heading", { level: 2, name: "Another Promo" });
    gate.release();
    await screen.findByText("Moved out of spam.");
    await waitFor(() => expect(rows()).toHaveLength(1));
    expect(second.contains(document.activeElement)).toBe(true);
    expect(within(second).getByRole("heading", { level: 2 }).textContent).toBe("Another Promo");
  });

  it("a late delete answer does not close or move focus from what the person opened since", async () => {
    const gate = holdMatching((call) => call.method === "POST" && call.path.includes(`/forms/${formIds.contact}/submissions/delete`) && !call.path.includes("dryRun=true"));
    openPage(`/forms/${formIds.contact}`, {}, gate.around);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-delete");
    fireEvent.click(within(detail).getByTestId("submission-delete"));
    const dialog = await screen.findByTestId("delete-submission-dialog");
    const confirm = within(dialog).getByTestId("delete-submission-confirm") as HTMLButtonElement;
    await waitFor(() => expect(confirm.disabled).toBe(false));
    gate.hold();
    fireEvent.click(confirm);
    fireEvent.click(screen.getByTestId(`open-${submissionIds.markup}`));
    const second = await screen.findByTestId("submission-detail");
    await within(second).findByRole("heading", { level: 2, name: "Grace <b>Hopper</b>" });
    gate.release();
    await screen.findByText("Submission deleted.");
    await waitFor(() => expect(rows()).toHaveLength(5));
    expect(within(screen.getByTestId("submission-detail")).getByRole("heading", { level: 2 }).textContent).toBe("Grace <b>Hopper</b>");
    await waitFor(() => expect(within(screen.getByTestId("submission-detail")).getByRole("heading", { level: 2 })).toBe(document.activeElement));
  });

  it("closes an open submission when the filter changes", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    await screen.findByTestId("submission-detail");
    fireEvent.click(screen.getByTestId("forms-filter-handled"));
    await waitFor(() => expect(screen.queryByTestId("submission-detail")).toBeNull());
    await waitFor(() => expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.handled]));
  });

  it("the tick on a row only handles that row and keeps focus in the list", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await screen.findByText("Marked as handled.");
    await waitFor(() => expect(rows()).toHaveLength(5));
    expect(screen.queryByTestId("submission-detail")).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId(`open-${submissionIds.norwegian}`)));
  });

  it("on a phone the tick on a row opens nothing and keeps focus in the list", async () => {
    width = 600;
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await screen.findByText("Marked as handled.");
    await waitFor(() => expect(rows()).toHaveLength(5));
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.queryByTestId("submission-detail")).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId(`open-${submissionIds.norwegian}`)));
  });

  it("shows a failed write inside the open submission on a phone", async () => {
    width = 600;
    openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) => internalFailure(call) ?? inner(call));
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const dialog = await screen.findByRole("dialog");
    await within(dialog).findByTestId("submission-handle");
    fireEvent.click(within(dialog).getByTestId("submission-handle"));
    expect(await within(dialog).findByText("The write failed.")).toBeTruthy();
  });

  it("shows a failed Not spam inside the open submission on a phone", async () => {
    width = 600;
    openPage(`/forms/${formIds.contact}/spam`, {}, (inner) => (call) => internalFailure(call) ?? inner(call));
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.spam}`));
    const dialog = await screen.findByRole("dialog");
    await within(dialog).findByTestId("submission-not-spam");
    fireEvent.click(within(dialog).getByTestId("submission-not-spam"));
    expect(await within(dialog).findByText("The write failed.")).toBeTruthy();
  });

  it("Next fetches the next page, shows it loading, and a slow page doesn't replace what the person opens meanwhile", async () => {
    const gate = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor="));
    openPage(`/forms/${formIds.contact}`, { many: true }, gate.around);
    await openInbox();
    expect(rows()).toHaveLength(20);
    const last = rows()[19]!.getAttribute("data-submission")!;
    fireEvent.click(screen.getByTestId(`open-${last}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-next");
    gate.hold();
    fireEvent.click(within(detail).getByTestId("submission-next"));
    expect(await within(detail).findByTestId("submission-next-loading")).toBeTruthy();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Ada Lovelace" });
    gate.release();
    await waitFor(() => expect(rows()).toHaveLength(26));
    expect(within(screen.getByTestId("submission-detail")).getByRole("heading", { level: 2 }).textContent).toBe("Ada Lovelace");
  });

  it("Next and the right arrow key open the first submission of the next page", async () => {
    openPage(`/forms/${formIds.contact}`, { many: true });
    await openInbox();
    const last = rows()[19]!.getAttribute("data-submission")!;
    fireEvent.click(screen.getByTestId(`open-${last}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-next");
    fireEvent.keyDown(window, { key: "ArrowRight" });
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Visitor 15" });
    expect(rows()).toHaveLength(26);
  });

  it("handling the last loaded row fetches the next page instead of closing and opens the next submission", async () => {
    const gate = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor="));
    openPage(`/forms/${formIds.contact}`, { many: true }, gate.around);
    await openInbox();
    const last = rows()[19]!.getAttribute("data-submission")!;
    fireEvent.click(screen.getByTestId(`open-${last}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-handle");
    gate.hold();
    fireEvent.click(within(detail).getByTestId("submission-handle"));
    expect(await within(detail).findByTestId("submission-next-loading")).toBeTruthy();
    gate.release();
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Visitor 15" });
    await waitFor(() => expect(rows()).toHaveLength(25));
  });

  it("handling the last loaded row doesn't let the slow next page override what is opened meanwhile", async () => {
    const gate = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor="));
    openPage(`/forms/${formIds.contact}`, { many: true }, gate.around);
    await openInbox();
    const last = rows()[19]!.getAttribute("data-submission")!;
    fireEvent.click(screen.getByTestId(`open-${last}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-handle");
    gate.hold();
    fireEvent.click(within(detail).getByTestId("submission-handle"));
    expect(await within(detail).findByTestId("submission-next-loading")).toBeTruthy();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Ada Lovelace" });
    gate.release();
    await waitFor(() => expect(rows()).toHaveLength(25));
    expect(within(screen.getByTestId("submission-detail")).getByRole("heading", { level: 2 }).textContent).toBe("Ada Lovelace");
  });

  it("says someone else deleted it when delete answers changed 0", async () => {
    openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) =>
      call.method === "POST" && call.path.includes(`/forms/${formIds.contact}/submissions/delete`) && !call.path.includes("dryRun=true")
        ? { status: 200, body: { form: formIds.contact, submissions: [], changed: 0 } }
        : inner(call),
    );
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-delete");
    fireEvent.click(within(detail).getByTestId("submission-delete"));
    const dialog = await screen.findByTestId("delete-submission-dialog");
    const confirm = within(dialog).getByTestId("delete-submission-confirm") as HTMLButtonElement;
    await waitFor(() => expect(confirm.disabled).toBe(false));
    fireEvent.click(confirm);
    expect(await screen.findByText("Already deleted.")).toBeTruthy();
    expect(screen.queryByText("Submission deleted.")).toBeNull();
  });
});

describe("the submission's reading", () => {
  it("shows a checked checkbox's answer as Yes, once, and leaves the CSV alone", async () => {
    expect(createI18n("nb").t("forms.answer.yes")).toBe("Ja");
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    const agree = await waitFor(() => {
      const found = detail.querySelector('[data-answer-key="agree"]');
      expect(found).toBeTruthy();
      return found!;
    });
    expect(within(agree as HTMLElement).getAllByText("I agree to the terms")).toHaveLength(1);
    expect(within(agree as HTMLElement).getByText("Yes")).toBeTruthy();
  });

  it("shows no Handled by fact when nobody has handled it, and shows who when someone has", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-facts");
    expect(within(detail).queryByTestId("submission-fact-handled-by")).toBeNull();
    expect(detail.textContent).not.toContain("Not handled");
    cleanup();

    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId("forms-filter-handled"));
    fireEvent.click(await screen.findByTestId(`open-${submissionIds.handled}`));
    const handled = await screen.findByTestId("submission-detail");
    expect((await within(handled).findByTestId("submission-fact-handled-by")).textContent).toContain("Nora Berg");
  });

  it("keeps a space on both sides of the dot between facts, also when a text is cut", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    const latest = rowOf(submissionIds.latest);
    expect(within(latest).getByTestId("row-second").textContent).toContain(" · English");
    const empty = rowOf(submissionIds.empty);
    expect(within(empty).getByTestId("row-second").textContent).toContain("English · Deletes");
    for (const sep of empty.querySelectorAll(".forms-row-sep")) {
      expect(sep.textContent).toBe(" · ");
    }
  });
});

describe("recipients", () => {
  it("says what recipients are for, what an empty list means, saves and clears them and shows the core's refusal", async () => {
    const { host } = openPage(`/forms/${formIds.contact}/recipients`);
    expect(await screen.findByText("New submissions are emailed to these addresses.")).toBeTruthy();
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    expect(box.value).toBe("owner@example.com\nbackup@example.com");
    expect(screen.queryByTestId("forms-recipients-empty")).toBeNull();

    fireEvent.change(box, { target: { value: "new@example.com\n\nsecond@example.com\n" } });
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    await screen.findByText("Saved 2 recipients.");
    expect(under(host, `/forms/${formIds.contact}/recipients`).find((c) => c.method === "PUT")?.body).toEqual({
      recipients: ["new@example.com", "second@example.com"],
      expected: ["owner@example.com", "backup@example.com"],
    });

    fireEvent.change(box, { target: { value: "not-an-address" } });
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    expect((await screen.findAllByText(/A plain email address of at most 254 characters is needed\./)).length).toBeGreaterThan(0);
    expect(document.querySelector(".notice-danger")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);

    fireEvent.change(box, { target: { value: "" } });
    expect(screen.getByTestId("forms-recipients-empty").textContent).toContain("No recipients configured.");
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    await screen.findByText("Saved 0 recipients.");
    expect(under(host, `/forms/${formIds.contact}/recipients`).at(-1)?.body).toEqual({ recipients: [], expected: ["new@example.com", "second@example.com"] });
    expect(screen.getByTestId("forms-recipients-empty").textContent).toContain("No recipients configured.");
  });

  it("says an empty list has nobody getting an email on open", async () => {
    openPage(`/forms/${formIds.volunteer}/recipients`);
    expect((await screen.findByTestId("forms-recipients-empty")).textContent).toContain("No recipients configured.");
  });
});

describe("the form page", () => {
  it("says each thing once: the title, state, Edit form and the tabs with their numbers, without the row of chips", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    const header = document.querySelector(".page-header")!;
    expect(within(header as HTMLElement).getAllByRole("heading", { level: 1 }).map((h) => h.textContent)).toEqual(["Contact us"]);
    expect(within(header as HTMLElement).getAllByText("Library")).toHaveLength(1);
    expect(within(header as HTMLElement).getAllByText("Live")).toHaveLength(1);
    expect(within(header as HTMLElement).queryByTestId("forms-unhandled")).toBeNull();
    expect(within(header as HTMLElement).queryByText("3 unhandled")).toBeNull();
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("6");
    expect(screen.getByTestId("forms-tab-spam-count").textContent).toBe("1");
    expect(screen.getByTestId("forms-edit-form")).toBeTruthy();
    expect(screen.getByTestId("forms-filter-unhandled").textContent).toBe("Unhandled");
  });

  it("deleting a form with submissions says how many there are and that they stay readable", async () => {
    const host = fakeHost((call) => {
      const url = new URL(call.path, "https://cms.example.com");
      if (url.pathname === `${BASE}/entries/${formIds.contact}/delete` && call.method === "POST") {
        return {
          status: 200,
          headers: { "aronia-confirm-token": "ct_delete_form" },
          body: {
            entry: { id: formIds.contact, type: "form", locale: "en", sys: { site: "main", version: null, revision: 1, status: "published", title: "Contact us", url: null, locales: ["en"], createdAt: "2026-01-01T00:00:00Z", updatedAt: "2026-01-01T00:00:00Z", publishedAt: "2026-01-01T00:00:00Z", firstPublishedAt: "2026-01-01T00:00:00Z", parent: null, leases: [] }, fields: {} },
            draft: null,
            changes: [],
            sideEffects: [],
            warnings: [],
            links: { preview: null, admin: null, live: null },
            undo: null,
          },
        };
      }
      return formsHost()(call);
    });
    render(
      <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
        <StoryRouter path={`/entries/${formIds.contact}`}>
          <EntryActionDialog action="delete" entry={formIds.contact} title="Contact us" changeset={null} type="form" onClose={() => {}} onDone={() => {}} />
        </StoryRouter>
      </FakeAdmin>,
    );
    const note = await screen.findByTestId("form-delete-submissions");
    expect(note.textContent).toContain("This form has 8 submissions.");
    expect(note.textContent).toContain("1 of them is in spam.");
    expect(note.textContent).toContain("They remain readable in Forms until their retention period expires.");
    expect(calls(host, "/forms")[0]?.path).toBe(`${BASE}/forms`);
  });

  it("does not read the forms for another kind of entry", async () => {
    const host = fakeHost(formsHost());
    render(
      <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
        <StoryRouter path={`/entries/${formIds.contact}`}>
          <EntryActionDialog action="delete" entry={formIds.contact} title="Contact us" changeset={null} type="landingPage" onClose={() => {}} onDone={() => {}} />
        </StoryRouter>
      </FakeAdmin>,
    );
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(calls(host, "/forms")).toEqual([]);
  });
});

describe("a phone's width", () => {
  it("opens one submission in a dialog and offers Undo there after handling", async () => {
    width = 600;
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    expect(screen.queryByTestId("submission-detail")).toBeNull();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const dialog = await screen.findByRole("dialog");
    const detail = within(dialog).getByTestId("submission-detail");
    expect(await within(detail).findByTestId("submission-handle")).toBeTruthy();
    fireEvent.click(within(detail).getByTestId("submission-handle"));
    await within(dialog).findByText("Marked as handled.");
    expect(within(dialog).getByRole("button", { name: "Undo" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("the review's blockers and faults", () => {
  const failedRead = (detail: string) => ({
    status: 500,
    body: { type: "about:blank", title: "Something went wrong", status: 500, code: "internal", reason: "internal", detail, hint: "Try again." },
  });

  it("keeps the forms list with a notice when its refresh fails", async () => {
    let fail = false;
    const { queries } = openPage("/forms", {}, (inner) => (call) => {
      if (fail && call.method === "GET" && call.path === `${BASE}/forms`) return failedRead("The forms could not be read.");
      return inner(call);
    });
    await screen.findByTestId("forms-list");
    fail = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", "list"] });
    });
    expect(await screen.findByText("The forms could not be read.")).toBeTruthy();
    expect(screen.getByTestId("forms-list")).toBeTruthy();
  });

  it("keeps the inbox list with a notice when its refresh fails", async () => {
    let fail = false;
    const { queries } = openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) => {
      if (fail && call.method === "GET" && call.path.split("?")[0] === `${BASE}/forms/${formIds.contact}/submissions`) return failedRead("The submissions could not be read.");
      return inner(call);
    });
    await openInbox();
    fail = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "submissions"] });
    });
    expect(await screen.findByText("The submissions could not be read.")).toBeTruthy();
    expect(rows()).toHaveLength(6);
  });

  it("keeps an open submission's answers with a notice when its refresh fails, and still says when it is gone", async () => {
    let fail = false;
    let gone = false;
    const { queries } = openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) => {
      if (call.method === "GET" && call.path === `${BASE}/forms/${formIds.contact}/submissions/${submissionIds.latest}`) {
        if (gone) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "submission", detail: "There is no submission with that id.", hint: null } };
        if (fail) return failedRead("The submission could not be read.");
      }
      return inner(call);
    });
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Ada Lovelace" });
    fail = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "submission", submissionIds.latest] });
    });
    expect(await screen.findByText("The submission could not be read.")).toBeTruthy();
    expect(screen.getByTestId("submission-answers").textContent).toContain("Hello! Is the reading room open on Sunday?");
    fail = false;
    gone = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "submission", submissionIds.latest] });
    });
    expect(await screen.findByTestId("submission-gone")).toBeTruthy();
  });

  it("keeps the form page and typed recipients when forms.list refresh fails", async () => {
    let fail = false;
    const { queries } = openPage(`/forms/${formIds.contact}/recipients`, {}, (inner) => (call) => {
      if (fail && call.method === "GET" && call.path === `${BASE}/forms`) return failedRead("The forms could not be read.");
      return inner(call);
    });
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "typed@example.com" } });
    fail = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", "list"] });
    });
    expect(await screen.findByText("The forms could not be read.")).toBeTruthy();
    expect((screen.getByRole("textbox", { name: "Email addresses" }) as HTMLTextAreaElement).value).toBe("typed@example.com");
  });

  it("keeps typed recipients when the recipients query refresh fails", async () => {
    let fail = false;
    const { queries } = openPage(`/forms/${formIds.contact}/recipients`, {}, (inner) => (call) => {
      if (fail && call.method === "GET" && call.path === `${BASE}/forms/${formIds.contact}/recipients`) return failedRead("The recipients could not be read.");
      return inner(call);
    });
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "typed@example.com" } });
    fail = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "recipients"] });
    });
    expect(await screen.findByText("The recipients could not be read.")).toBeTruthy();
    expect((screen.getByRole("textbox", { name: "Email addresses" }) as HTMLTextAreaElement).value).toBe("typed@example.com");
  });

  it("Next with a failing next page says so inside the submission and stays on it", async () => {
    openPage(`/forms/${formIds.contact}`, { many: true }, (inner) => (call) => {
      if (call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor=")) return failedRead("The next page could not be read.");
      return inner(call);
    });
    await openInbox();
    const last = rows()[19]!.getAttribute("data-submission")!;
    fireEvent.click(screen.getByTestId(`open-${last}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-next");
    const before = within(detail).getByRole("heading", { level: 2 }).textContent;
    fireEvent.click(within(detail).getByTestId("submission-next"));
    expect(await within(detail).findByText("The next page could not be read.")).toBeTruthy();
    expect(within(screen.getByTestId("submission-detail")).getByRole("heading", { level: 2 }).textContent).toBe(before);
  });

  it("fetches the next page when the list becomes empty after handling", async () => {
    const gate = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor="));
    openPage(`/forms/${formIds.contact}`, { pageSize: 1 }, gate.around);
    await openInbox();
    expect(rows()).toHaveLength(1);
    gate.hold();
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await screen.findByText("Marked as handled.");
    await waitFor(() => expect(screen.getAllByText("Loading…").length).toBeGreaterThan(0));
    expect(screen.queryByText("No submissions are waiting")).toBeNull();
    gate.release();
    await screen.findByTestId(`open-${submissionIds.norwegian}`);
    expect(rows()).toHaveLength(1);
  });

  it("fetches the next page when the list becomes empty after deleting", async () => {
    const gate = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor="));
    openPage(`/forms/${formIds.contact}`, { pageSize: 1 }, gate.around);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-delete");
    fireEvent.click(within(detail).getByTestId("submission-delete"));
    const dialog = await screen.findByTestId("delete-submission-dialog");
    const confirm = within(dialog).getByTestId("delete-submission-confirm") as HTMLButtonElement;
    await waitFor(() => expect(confirm.disabled).toBe(false));
    gate.hold();
    fireEvent.click(confirm);
    await screen.findByText("Submission deleted.");
    await waitFor(() => expect(screen.getAllByText("Loading…").length).toBeGreaterThan(0));
    expect(screen.queryByText("No submissions are waiting")).toBeNull();
    gate.release();
    await screen.findByTestId(`open-${submissionIds.norwegian}`);
    expect(rows()).toHaveLength(1);
  });

  it("fetches the next page when the spam folder becomes empty", async () => {
    const gate = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor="));
    openPage(`/forms/${formIds.contact}/spam`, { pageSize: 1, twoSpam: true }, gate.around);
    await openInbox();
    expect(rows()).toHaveLength(1);
    gate.hold();
    fireEvent.click(screen.getByTestId(`not-spam-${submissionIds.spam}`));
    await screen.findByText("Moved out of spam.");
    await waitFor(() => expect(screen.getAllByText("Loading…").length).toBeGreaterThan(0));
    expect(screen.queryByText("No spam")).toBeNull();
    gate.release();
    await screen.findByTestId(`open-${submissionIds.spam2}`);
    expect(rows()).toHaveLength(1);
  });

  it("follows the server's recipients until the person types, sends what was read as expected, and on conflict keeps the text and shows the list now", async () => {
    let server = ["owner@example.com", "backup@example.com"];
    const puts: { recipients: string[]; expected?: string[] }[] = [];
    const { queries } = openPage(`/forms/${formIds.contact}/recipients`, {}, (inner) => (call) => {
      const url = new URL(call.path, "https://cms.example.com");
      if (url.pathname === `${BASE}/forms/${formIds.contact}/recipients`) {
        if (call.method === "GET") return { status: 200, body: { form: formIds.contact, site: "main", recipients: server } };
        if (call.method === "PUT") {
          const body = call.body as { recipients: string[]; expected?: string[] };
          puts.push(body);
          const same =
            body.expected !== undefined &&
            body.expected.length === server.length &&
            body.expected.every((address) => server.some((other) => other.toLowerCase() === address.toLowerCase()));
          if (!same) {
            return {
              status: 409,
              body: {
                type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "concurrentChange",
                detail: "The recipients changed since they were read.", hint: "Read the recipients again and save your changes.",
              },
            };
          }
          server = body.recipients;
          return { status: 200, body: { form: formIds.contact, count: server.length } };
        }
      }
      return inner(call);
    });
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    expect(box.value).toBe("owner@example.com\nbackup@example.com");
    // Until the person types, the box follows the server's list.
    server = ["colleague@example.com"];
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "recipients"] });
    });
    await waitFor(() => expect(box.value).toBe("colleague@example.com"));
    // Once typed, a newer server list doesn't replace the text.
    fireEvent.change(box, { target: { value: "mine@example.com" } });
    server = ["newer@example.com"];
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "recipients"] });
    });
    await waitFor(() => expect(box.value).toBe("mine@example.com"));
    // Saving sends the list read; the changed stored list gives a conflict.
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    expect(await screen.findByTestId("forms-recipients-conflict")).toBeTruthy();
    expect(screen.getByTestId("forms-recipients-now").textContent).toContain("newer@example.com");
    expect(box.value).toBe("mine@example.com");
    expect(puts.at(-1)).toEqual({ recipients: ["mine@example.com"], expected: ["colleague@example.com"] });
    expect(server).toEqual(["newer@example.com"]);
    // After seeing the current list, saving again uses it as expected.
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    await screen.findByText("Saved 1 recipient.");
    expect(puts.at(-1)).toEqual({ recipients: ["mine@example.com"], expected: ["newer@example.com"] });
    expect(server).toEqual(["mine@example.com"]);
  });

  it("names the line and marks the field invalid for a wrong address among many", async () => {
    const { host } = openPage(`/forms/${formIds.contact}/recipients`);
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "first@example.com\nnot-an-address\nthird@example.com" } });
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    expect((await screen.findAllByText("Line 2: A plain email address of at most 254 characters is needed.")).length).toBeGreaterThan(0);
    expect(box.getAttribute("aria-invalid")).toBe("true");
    const put = under(host, `/forms/${formIds.contact}/recipients`).find((c) => c.method === "PUT");
    expect(put?.body).toMatchObject({ recipients: ["first@example.com", "not-an-address", "third@example.com"] });
  });

  it("asks before leaving with unsaved recipients", async () => {
    openPage(`/forms/${formIds.contact}/recipients`);
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "typed@example.com" } });
    fireEvent.click(screen.getByTestId("forms-tab-inbox"));
    const dialog = await screen.findByTestId("recipients-leave-dialog");
    expect(within(dialog).getByText("Leave without saving recipients?")).toBeTruthy();
    fireEvent.click(within(dialog).getByTestId("recipients-leave-stay"));
    await waitFor(() => expect(screen.queryByTestId("recipients-leave-dialog")).toBeNull());
    expect((screen.getByRole("textbox", { name: "Email addresses" }) as HTMLTextAreaElement).value).toBe("typed@example.com");
    fireEvent.click(screen.getByTestId("forms-tab-inbox"));
    const again = await screen.findByTestId("recipients-leave-dialog");
    fireEvent.click(within(again).getByTestId("recipients-leave-go"));
    await openInbox();
  });

  it("resets the recipients box and edited state for another form", async () => {
    const { router } = openPage(`/forms/${formIds.contact}/recipients`);
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "typed@example.com" } });
    act(() => {
      void router.navigate({ to: "/forms/$form/recipients", params: { form: formIds.volunteer }, search: {} });
    });
    const dialog = await screen.findByTestId("recipients-leave-dialog");
    fireEvent.click(within(dialog).getByTestId("recipients-leave-go"));
    await waitFor(() => expect(screen.getByRole("heading", { level: 1, name: "Volunteer signup" })).toBeTruthy());
    const next = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    expect(next.value).toBe("");
    expect(screen.getByTestId("forms-recipients-empty")).toBeTruthy();
  });

  it("Undo works while the next page is still loading after the last loaded row is handled", async () => {
    const gate = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor="));
    const { host } = openPage(`/forms/${formIds.contact}`, { many: true }, gate.around);
    await openInbox();
    const last = rows()[19]!.getAttribute("data-submission")!;
    fireEvent.click(screen.getByTestId(`open-${last}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-handle");
    gate.hold();
    fireEvent.click(within(detail).getByTestId("submission-handle"));
    await within(detail).findByTestId("submission-next-loading");
    const toast = await screen.findByTestId("toast");
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() =>
      expect(under(host, `/forms/${formIds.contact}/submissions/handled`).filter((c) => (c.body as { handled?: boolean } | null)?.handled === false).length).toBe(1),
    );
    gate.release();
    await waitFor(() => expect(screen.queryByTestId("submission-next-loading")).toBeNull());
  });

  it("remembers a submission's neighbours when it is opened, so Next and Previous stay alive if a colleague handles it", async () => {
    let hideOla = false;
    const { queries } = openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) => {
      const answer = inner(call);
      if (
        hideOla &&
        call.method === "GET" &&
        call.path.includes(`/forms/${formIds.contact}/submissions?`) &&
        answer &&
        "body" in answer &&
        answer.body &&
        typeof answer.body === "object" &&
        !Array.isArray(answer.body) &&
        Array.isArray((answer.body as { items?: unknown }).items)
      ) {
        const body = answer.body as { items: { id: string }[]; next: string | null };
        return { ...answer, body: { ...body, items: body.items.filter((row) => row.id !== submissionIds.norwegian) } };
      }
      return answer;
    });
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.norwegian}`));
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Ola Nordmann" });
    hideOla = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "submissions"] });
    });
    await waitFor(() => expect(rows()).toHaveLength(5));
    const open = screen.getByTestId("submission-detail");
    expect((within(open).getByTestId("submission-previous") as HTMLButtonElement).disabled).toBe(false);
    expect((within(open).getByTestId("submission-next") as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(within(open).getByTestId("submission-next"));
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Grace <b>Hopper</b>" });
  });

  it("Undo by keyboard focuses the row that came back", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    const toast = await screen.findByTestId("toast");
    const undo = within(toast).getByRole("button", { name: "Undo" });
    undo.focus();
    fireEvent.click(undo);
    await screen.findByText("Marked as unhandled.");
    await waitFor(() => expect(rows()).toHaveLength(6));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId(`open-${submissionIds.latest}`)));
  });

  it("marks the open submission's row with aria-current", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    await screen.findByTestId("submission-detail");
    expect(screen.getByTestId(`open-${submissionIds.latest}`).getAttribute("aria-current")).toBe("true");
    expect(screen.getByTestId(`open-${submissionIds.norwegian}`).getAttribute("aria-current")).toBeNull();
  });

  it("reads the list and counts again every minute while the page is visible, without moving the open submission or focus", async () => {
    const { queries } = openPage("/forms");
    await screen.findByTestId("forms-list");
    const list = queries.getQueryCache().find({ queryKey: ["forms", "list"] })?.options as { refetchInterval?: unknown; refetchIntervalInBackground?: unknown } | undefined;
    expect(list?.refetchInterval).toBe(60_000);
    expect(list?.refetchIntervalInBackground).toBe(false);
    cleanup();

    const inbox = openPage(`/forms/${formIds.contact}`);
    await openInbox();
    const submissions = inbox.queries.getQueryCache().find({ queryKey: ["forms", formIds.contact, "submissions", "inbox", "unhandled"] })?.options as { refetchInterval?: unknown; refetchIntervalInBackground?: unknown } | undefined;
    expect(submissions?.refetchInterval).toBe(60_000);
    expect(submissions?.refetchIntervalInBackground).toBe(false);
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    const handle = await within(detail).findByTestId("submission-handle");
    handle.focus();
    const before = under(inbox.host, `/forms/${formIds.contact}/submissions`).length;
    await act(async () => {
      await inbox.queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "submissions"] });
    });
    await waitFor(() => expect(under(inbox.host, `/forms/${formIds.contact}/submissions`).length).toBeGreaterThan(before));
    expect(within(screen.getByTestId("submission-detail")).getByRole("heading", { level: 2 }).textContent).toBe("Ada Lovelace");
    expect(document.activeElement).toBe(handle);
  });

  it("draws Previous and Next with the left and right arrow icons", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.norwegian}`));
    const detail = await screen.findByTestId("submission-detail");
    expect((await within(detail).findByTestId("submission-previous")).querySelector("path")?.getAttribute("d")).toBe("M19 12H5m6 6-6-6 6-6");
    expect(within(detail).getByTestId("submission-next").querySelector("path")?.getAttribute("d")).toBe("M5 12h14m-6-6 6 6-6 6");
  });
});

describe("the inbox's state", () => {
  const isSubmissionsGet = (call: Call) => call.method === "GET" && call.path.split("?")[0] === `${BASE}/forms/${formIds.contact}/submissions`;
  const isFormsListGet = (call: Call) => call.method === "GET" && call.path === `${BASE}/forms`;
  const unavailableSubmission = () => ({ status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "submission", detail: "There is no submission with that id.", hint: null } });

  /** Holds matching calls after taking their answer, so the answer is what the host read before a change. */
  function holdSnapshot(match: (call: Call) => boolean) {
    let left = 0;
    const waiting: (() => void)[] = [];
    return {
      hold: (count = 1) => {
        left = count;
      },
      release: () => {
        left = 0;
        waiting.splice(0).forEach((resolve) => resolve());
      },
      around: (inner: Handler): Handler => async (call) => {
        if (left > 0 && match(call)) {
          left--;
          const answer = await inner(call);
          await new Promise<void>((resolve) => waiting.push(resolve));
          return answer;
        }
        return inner(call);
      },
    };
  }

  it("keeps the undone submission open and listed when Undo comes before the next page", async () => {
    const gate = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor="));
    const { host } = openPage(`/forms/${formIds.contact}`, { many: true }, gate.around);
    await openInbox();
    const last = rows()[19]!.getAttribute("data-submission")!;
    fireEvent.click(screen.getByTestId(`open-${last}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-handle");
    gate.hold();
    fireEvent.click(within(detail).getByTestId("submission-handle"));
    await within(detail).findByTestId("submission-next-loading");
    const toast = await screen.findByTestId("toast");
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() =>
      expect(under(host, `/forms/${formIds.contact}/submissions/handled`).filter((c) => (c.body as { handled?: boolean } | null)?.handled === false).length).toBe(1),
    );
    await screen.findByText("Marked as unhandled.");
    gate.release();
    await waitFor(() => expect(screen.queryByTestId("submission-next-loading")).toBeNull());
    await waitFor(() => expect(rows().map((row) => row.getAttribute("data-submission"))).toContain(last));
    expect(within(screen.getByTestId("submission-detail")).getByRole("heading", { level: 2 }).textContent).toBe("Visitor 14");
    expect(rows().some((row) => row.getAttribute("data-submission") === submissionIds.latest)).toBe(true);
  });

  it("a refresh that read the list before a tick cannot put the row or counts back", async () => {
    const stale = holdSnapshot((call) => isFormsListGet(call) || isSubmissionsGet(call));
    const { host, queries } = openPage(`/forms/${formIds.contact}`, {}, stale.around);
    await openInbox();
    const beforeForms = calls(host, "/forms").length;
    const beforeSubs = under(host, `/forms/${formIds.contact}/submissions`).length;
    stale.hold(2);
    act(() => {
      void queries.invalidateQueries({ queryKey: ["forms"] });
    });
    await waitFor(() => {
      expect(calls(host, "/forms").length).toBeGreaterThan(beforeForms);
      expect(under(host, `/forms/${formIds.contact}/submissions`).length).toBeGreaterThan(beforeSubs);
    });
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await screen.findByText("Marked as handled.");
    await waitFor(() => expect(rows()).toHaveLength(5));
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("5");
    stale.release();
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(rows()).toHaveLength(5);
    expect(screen.queryByTestId(`open-${submissionIds.latest}`)).toBeNull();
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("5");
  });

  it("Show more that read its page before a tick cannot put the row back or change counts", async () => {
    const stale = holdSnapshot((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor="));
    const { host } = openPage(`/forms/${formIds.contact}`, { many: true }, stale.around);
    await openInbox();
    const before = under(host, `/forms/${formIds.contact}/submissions`).length;
    stale.hold(1);
    fireEvent.click(screen.getByTestId("forms-more"));
    await waitFor(() => expect(under(host, `/forms/${formIds.contact}/submissions`).length).toBeGreaterThan(before));
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await screen.findByText("Marked as handled.");
    await waitFor(() => expect(screen.queryByTestId(`open-${submissionIds.latest}`)).toBeNull());
    await waitFor(() => expect(rows()).toHaveLength(20));
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("25");
    stale.release();
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(rows()).toHaveLength(20);
    expect(screen.queryByTestId(`open-${submissionIds.latest}`)).toBeNull();
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("25");
  });

  it("Not spam holds its row and counts when a refresh read the spam list before", async () => {
    const stale = holdSnapshot((call) => isFormsListGet(call) || isSubmissionsGet(call));
    const { host, queries } = openPage(`/forms/${formIds.contact}/spam`, {}, stale.around);
    await openInbox();
    expect(rows()).toHaveLength(1);
    const beforeForms = calls(host, "/forms").length;
    const beforeSubs = under(host, `/forms/${formIds.contact}/submissions`).length;
    stale.hold(2);
    act(() => {
      void queries.invalidateQueries({ queryKey: ["forms"] });
    });
    await waitFor(() => {
      expect(calls(host, "/forms").length).toBeGreaterThan(beforeForms);
      expect(under(host, `/forms/${formIds.contact}/submissions`).length).toBeGreaterThan(beforeSubs);
    });
    fireEvent.click(screen.getByTestId(`not-spam-${submissionIds.spam}`));
    await screen.findByText("Moved out of spam.");
    await waitFor(() => expect(rows()).toHaveLength(0));
    expect(screen.getByTestId("forms-tab-spam-count").textContent).toBe("0");
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("7");
    stale.release();
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(rows()).toHaveLength(0);
    expect(screen.getByTestId("forms-tab-spam-count").textContent).toBe("0");
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("7");
  });

  it("Delete holds the row and counts when a refresh read them before", async () => {
    const stale = holdSnapshot((call) => isFormsListGet(call) || isSubmissionsGet(call));
    const { host, queries } = openPage(`/forms/${formIds.contact}`, {}, stale.around);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    fireEvent.click(await within(detail).findByTestId("submission-delete"));
    const dialog = await screen.findByTestId("delete-submission-dialog");
    const confirm = within(dialog).getByTestId("delete-submission-confirm") as HTMLButtonElement;
    await waitFor(() => expect(confirm.disabled).toBe(false));
    const beforeForms = calls(host, "/forms").length;
    const beforeSubs = under(host, `/forms/${formIds.contact}/submissions`).length;
    stale.hold(2);
    act(() => {
      void queries.invalidateQueries({ queryKey: ["forms"] });
    });
    await waitFor(() => {
      expect(calls(host, "/forms").length).toBeGreaterThan(beforeForms);
      expect(under(host, `/forms/${formIds.contact}/submissions`).length).toBeGreaterThan(beforeSubs);
    });
    fireEvent.click(confirm);
    await screen.findByText("Submission deleted.");
    await waitFor(() => expect(rows()).toHaveLength(5));
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("5");
    stale.release();
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(rows()).toHaveLength(5);
    expect(screen.queryByTestId(`open-${submissionIds.latest}`)).toBeNull();
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("5");
  });

  it("lets a person leave unsaved recipients when the form was deleted meanwhile", async () => {
    let deleted = false;
    const base = formsHost();
    const host = fakeHost((call) => {
      const url = new URL(call.path, "https://cms.example.com");
      if (deleted && call.method === "GET" && url.pathname === `${BASE}/forms`) {
        const answer = base(call);
        if (answer && "body" in answer && answer.body && typeof answer.body === "object" && !Array.isArray(answer.body)) {
          const body = answer.body as { items?: { id: string; deleted?: boolean }[] };
          return { ...answer, body: { ...body, items: (body.items ?? []).map((item) => (item.id === formIds.contact ? { ...item, deleted: true } : item)) } };
        }
      }
      if (deleted && url.pathname === `${BASE}/forms/${formIds.contact}/recipients`) {
        return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "entry", detail: "There is no form with that id.", hint: "List the forms with forms.list." } };
      }
      return base(call);
    });
    const { queries, router } = renderAt(`/forms/${formIds.contact}/recipients`, host);
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "typed@example.com" } });
    deleted = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", "list"] });
    });
    expect(await screen.findByTestId("forms-recipients-deleted")).toBeTruthy();
    fireEvent.click(screen.getAllByRole("link", { name: "Forms" })[0]!);
    await screen.findByRole("heading", { level: 1, name: "Forms" });
    expect(screen.queryByTestId("recipients-leave-dialog")).toBeNull();
    expect(router.state.location.pathname).toBe("/forms");
  });

  it("shows a failed write after the filter changed", async () => {
    const gate = holdMatching((call) => call.method === "POST" && call.path.includes(`/forms/${formIds.contact}/submissions/handled`));
    openPage(`/forms/${formIds.contact}`, {}, (inner) => gate.around((call) => internalFailure(call) ?? inner(call)));
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-handle");
    gate.hold();
    fireEvent.click(within(detail).getByTestId("submission-handle"));
    fireEvent.click(screen.getByTestId("forms-filter-all"));
    await waitFor(() => expect(screen.queryByTestId("submission-detail")).toBeNull());
    gate.release();
    expect(await screen.findByText("The write failed.")).toBeTruthy();
  });

  it("shows a failed Undo after the filter changed", async () => {
    const gate = holdMatching(
      (call) =>
        call.method === "POST" &&
        call.path.includes(`/forms/${formIds.contact}/submissions/handled`) &&
        (call.body as { handled?: boolean } | null)?.handled === false,
    );
    const failUndo: Handler = (call) =>
      call.method === "POST" &&
      call.path.includes(`/forms/${formIds.contact}/submissions/handled`) &&
      (call.body as { handled?: boolean } | null)?.handled === false
        ? internalFailure(call)
        : undefined;
    openPage(`/forms/${formIds.contact}`, {}, (inner) => gate.around((call) => failUndo(call) ?? inner(call)));
    await openInbox();
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await screen.findByText("Marked as handled.");
    fireEvent.click(screen.getByTestId("forms-filter-all"));
    await waitFor(() => expect(rows()).toHaveLength(7));
    gate.hold();
    const toast = await screen.findByTestId("toast");
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    gate.release();
    expect(await screen.findByText("The write failed.")).toBeTruthy();
  });

  it("after a conflict, follows a second colleague's list and sends the list the notice shows as expected", async () => {
    let server = ["owner@example.com", "backup@example.com"];
    const puts: { recipients: string[]; expected?: string[] }[] = [];
    const { queries } = openPage(`/forms/${formIds.contact}/recipients`, {}, (inner) => (call) => {
      const url = new URL(call.path, "https://cms.example.com");
      if (url.pathname === `${BASE}/forms/${formIds.contact}/recipients`) {
        if (call.method === "GET") return { status: 200, body: { form: formIds.contact, site: "main", recipients: server } };
        if (call.method === "PUT") {
          const body = call.body as { recipients: string[]; expected?: string[] };
          puts.push(body);
          const same =
            body.expected !== undefined &&
            body.expected.length === server.length &&
            body.expected.every((address) => server.some((other) => other.toLowerCase() === address.toLowerCase()));
          if (!same) {
            return {
              status: 409,
              body: {
                type: "about:blank",
                title: "Conflict",
                status: 409,
                code: "conflict",
                reason: "concurrentChange",
                detail: "The recipients changed since they were read.",
                hint: "Read the recipients again and save your changes.",
              },
            };
          }
          server = body.recipients;
          return { status: 200, body: { form: formIds.contact, count: server.length } };
        }
      }
      return inner(call);
    });
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "mine@example.com" } });
    server = ["first-colleague@example.com"];
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    const conflict = await screen.findByTestId("forms-recipients-conflict");
    expect(within(conflict).getByTestId("forms-recipients-now").textContent).toContain("first-colleague@example.com");
    expect(conflict.textContent).toContain("Showing the latest list — saving again will overwrite it.");
    expect(document.querySelectorAll(".forms-recipients-form .notice-warning")).toHaveLength(1);
    // A second colleague changes the list: the notice and expected both follow the next read.
    server = ["second-colleague@example.com"];
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "recipients"] });
    });
    await waitFor(() => expect(screen.getByTestId("forms-recipients-now").textContent).toContain("second-colleague@example.com"));
    expect(screen.getByTestId("forms-recipients-now").textContent).not.toContain("first-colleague@example.com");
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    await screen.findByText("Saved 1 recipient.");
    expect(puts.at(-1)).toEqual({ recipients: ["mine@example.com"], expected: ["second-colleague@example.com"] });
  });

  it("Next still works when a colleague handled the open submission and the one after it", async () => {
    let hide = false;
    const { queries } = openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) => {
      const answer = inner(call);
      if (
        hide &&
        call.method === "GET" &&
        call.path.includes(`/forms/${formIds.contact}/submissions?`) &&
        answer &&
        "body" in answer &&
        answer.body &&
        typeof answer.body === "object" &&
        !Array.isArray(answer.body) &&
        Array.isArray((answer.body as { items?: unknown }).items)
      ) {
        const body = answer.body as { items: { id: string }[]; next: string | null };
        return { ...answer, body: { ...body, items: body.items.filter((row) => row.id !== submissionIds.latest && row.id !== submissionIds.norwegian) } };
      }
      return answer;
    });
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Ada Lovelace" });
    hide = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "submissions"] });
    });
    await waitFor(() => expect(rows()).toHaveLength(4));
    const detail = screen.getByTestId("submission-detail");
    expect((within(detail).getByTestId("submission-next") as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(within(detail).getByTestId("submission-next"));
    await within(await screen.findByTestId("submission-detail")).findByRole("heading", { level: 2, name: "Grace <b>Hopper</b>" });
  });

  it("stops showing loading when the automatic next page fails", async () => {
    openPage(`/forms/${formIds.contact}`, { pageSize: 1 }, (inner) => (call) => {
      if (call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("cursor=")) {
        return {
          status: 500,
          body: { type: "about:blank", title: "Something went wrong", status: 500, code: "internal", reason: "internal", detail: "The next page could not be read.", hint: "Try again." },
        };
      }
      return inner(call);
    });
    await openInbox();
    expect(rows()).toHaveLength(1);
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await screen.findByText("Marked as handled.");
    expect(await screen.findByText("The next page could not be read.")).toBeTruthy();
    expect(screen.getAllByText("The next page could not be read.")).toHaveLength(1);
    await waitFor(() => expect(screen.queryByText("Loading…")).toBeNull());
    expect(screen.queryByText("No unhandled submissions")).toBeNull();
    expect(screen.getByTestId("forms-more")).toBeTruthy();
  });

  it("shows a wrong recipient once and clears it when the next save succeeds", async () => {
    openPage(`/forms/${formIds.contact}/recipients`);
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "not-an-address" } });
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    expect(await screen.findAllByText("Line 1: A plain email address of at most 254 characters is needed.")).toHaveLength(1);
    expect(box.getAttribute("aria-invalid")).toBe("true");
    fireEvent.change(box, { target: { value: "ok@example.com" } });
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    await screen.findByText("Saved 1 recipient.");
    expect(screen.queryByText("Line 1: A plain email address of at most 254 characters is needed.")).toBeNull();
    expect(box.getAttribute("aria-invalid")).not.toBe("true");
  });

  it("shows a failed handle once and clears it when the next attempt succeeds", async () => {
    let fail = true;
    openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) => {
      if (fail && call.method === "POST" && call.path.includes(`/forms/${formIds.contact}/submissions/handled`)) {
        return {
          status: 500,
          body: { type: "about:blank", title: "Something went wrong", status: 500, code: "internal", reason: "internal", detail: "The write failed.", hint: "Try again." },
        };
      }
      return inner(call);
    });
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    fireEvent.click(await within(detail).findByTestId("submission-handle"));
    expect(await screen.findAllByText("The write failed.")).toHaveLength(1);
    fail = false;
    fireEvent.click(within(screen.getByTestId("submission-detail")).getByTestId("submission-handle"));
    await screen.findByText("Marked as handled.");
    await waitFor(() => expect(screen.queryByText("The write failed.")).toBeNull());
  });

  it("names the line the person sees for a wrong recipient after a blank line", async () => {
    openPage(`/forms/${formIds.contact}/recipients`);
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "first@example.com\n\nnot-an-address\nthird@example.com" } });
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    expect(await screen.findAllByText("Line 3: A plain email address of at most 254 characters is needed.")).toHaveLength(1);
    expect(box.getAttribute("aria-invalid")).toBe("true");
  });

  it("keeps focus on the list's heading after Undo once the filter changed", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await screen.findByText("Marked as handled.");
    fireEvent.click(screen.getByTestId("forms-filter-handled"));
    await waitFor(() => expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.latest, submissionIds.handled]));
    const undo = within(screen.getByTestId("toast")).getByRole("button", { name: "Undo" });
    undo.focus();
    fireEvent.click(undo);
    await screen.findByText("Marked as unhandled.");
    await waitFor(() => expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.handled]));
    const heading = document.getElementById("forms-inbox-heading")!;
    await waitFor(() => expect(document.activeElement).toBe(heading));
  });

  it("keeps focus on the list's heading when a refresh removes the focused row", async () => {
    let hide = false;
    const { queries } = openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) => {
      const answer = inner(call);
      if (
        hide &&
        call.method === "GET" &&
        call.path.includes(`/forms/${formIds.contact}/submissions?`) &&
        answer &&
        "body" in answer &&
        answer.body &&
        typeof answer.body === "object" &&
        !Array.isArray(answer.body) &&
        Array.isArray((answer.body as { items?: unknown }).items)
      ) {
        const body = answer.body as { items: { id: string }[]; next: string | null };
        return { ...answer, body: { ...body, items: body.items.filter((row) => row.id !== submissionIds.latest) } };
      }
      return answer;
    });
    await openInbox();
    const row = screen.getByTestId(`open-${submissionIds.latest}`);
    row.focus();
    expect(document.activeElement).toBe(row);
    hide = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "submissions"] });
    });
    await waitFor(() => expect(rows()).toHaveLength(5));
    const heading = document.getElementById("forms-inbox-heading")!;
    await waitFor(() => expect(document.activeElement).toBe(heading));
  });

  it("disables the recipients field while saving", async () => {
    const gate = holdMatching((call) => call.method === "PUT" && call.path.includes(`/forms/${formIds.contact}/recipients`));
    openPage(`/forms/${formIds.contact}/recipients`, {}, gate.around);
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "new@example.com" } });
    gate.hold();
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    await waitFor(() => expect(box.disabled).toBe(true));
    gate.release();
    await screen.findByText("Saved 1 recipient.");
    await waitFor(() => expect(box.disabled).toBe(false));
  });

  it("shows no Handle or Delete on an opened submission that was deleted", async () => {
    let gone = false;
    const { queries } = openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) => {
      if (gone && call.method === "GET" && call.path === `${BASE}/forms/${formIds.contact}/submissions/${submissionIds.latest}`) return unavailableSubmission();
      return inner(call);
    });
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-handle");
    gone = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "submission", submissionIds.latest] });
    });
    expect(await within(screen.getByTestId("submission-detail")).findByTestId("submission-gone")).toBeTruthy();
    await waitFor(() => {
      expect(screen.queryByTestId("submission-handle")).toBeNull();
      expect(screen.queryByTestId("submission-unhandle")).toBeNull();
      expect(screen.queryByTestId("submission-delete")).toBeNull();
    });
  });

  it("fills the whole selected row with the selected background, including its action", async () => {
    openPage(`/forms/${formIds.contact}`);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    await screen.findByTestId("submission-detail");
    expect(rowOf(submissionIds.latest).className).toContain("forms-row-current");
    const css = readFileSync(join(process.cwd(), "src/styles.css"), "utf8");
    expect(css).toMatch(/\.forms-inbox-list \.forms-row-current\s*\{[^}]*background:\s*var\(--accent-soft\)/);
    expect(css).toMatch(/\.forms-inbox-list \.forms-row-current \.forms-row-open[^{]*\{[^}]*background:\s*none/);
  });

  it("switching the filter while a tick is under way reads the new filter's list again", async () => {
    const post = holdMatching((call) => call.method === "POST" && call.path.includes(`/forms/${formIds.contact}/submissions/handled`));
    const read = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions`) && call.path.includes("handled=true"));
    const { host } = openPage(`/forms/${formIds.contact}`, {}, (inner) => post.around(read.around(inner)));
    await openInbox();
    const postsBefore = under(host, `/forms/${formIds.contact}/submissions/handled`).length;
    const readsBefore = under(host, `/forms/${formIds.contact}/submissions`).filter((c) => c.path.includes("handled=true")).length;
    post.hold();
    read.hold();
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await waitFor(() => expect(under(host, `/forms/${formIds.contact}/submissions/handled`).length).toBeGreaterThan(postsBefore));
    fireEvent.click(screen.getByTestId("forms-filter-handled"));
    await waitFor(() => expect(under(host, `/forms/${formIds.contact}/submissions`).filter((c) => c.path.includes("handled=true")).length).toBeGreaterThan(readsBefore));
    expect(screen.getAllByText("Loading…").length).toBeGreaterThan(0);
    post.release();
    await screen.findByTestId(`open-${submissionIds.handled}`);
    read.release();
    await waitFor(() => expect(screen.getByTestId(`open-${submissionIds.latest}`)).toBeTruthy());
  });

  it("a quick tick after Undo keeps the undone row in the list and the count in step", async () => {
    const read = holdMatching((call) => call.method === "GET" && call.path.includes(`/forms/${formIds.contact}/submissions?`));
    const { host } = openPage(`/forms/${formIds.contact}`, {}, read.around);
    await openInbox();
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await waitFor(() => expect(rows()).toHaveLength(5));
    const readsBefore = under(host, `/forms/${formIds.contact}/submissions`).length;
    read.hold();
    fireEvent.click(within(screen.getByTestId("toast")).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(under(host, `/forms/${formIds.contact}/submissions`).length).toBeGreaterThan(readsBefore));
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("6");
    expect(screen.queryByTestId(`open-${submissionIds.latest}`)).toBeNull();
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.norwegian}`));
    await waitFor(() => expect(screen.getByTestId(`open-${submissionIds.latest}`)).toBeTruthy());
    await waitFor(() => expect(screen.queryByTestId(`open-${submissionIds.norwegian}`)).toBeNull());
    expect(rows()).toHaveLength(5);
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("5");
  });

  it("a failed write beside another does not subtract the count twice", async () => {
    const base = formsHost();
    let release = () => {};
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let holdFirst = false;
    let firstCommitted = false;
    const handlePath = `${BASE}/forms/${formIds.contact}/submissions/handled`;
    const host = fakeHost((call) => {
      if (call.method === "POST" && call.path === handlePath) {
        const body = call.body as { submissions?: string[] } | null;
        const id = body?.submissions?.[0];
        if (holdFirst && id === submissionIds.latest) {
          firstCommitted = true;
          const answer = base(call);
          return gate.then(() => answer);
        }
        if (id === submissionIds.norwegian) {
          return { status: 500, body: { type: "about:blank", title: "Something went wrong", status: 500, code: "internal", reason: "internal", detail: "The write failed.", hint: "Try again." } };
        }
      }
      return base(call);
    });
    renderAt(`/forms/${formIds.contact}`, host);
    await openInbox();
    holdFirst = true;
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.latest}`));
    await waitFor(() => expect(firstCommitted).toBe(true));
    fireEvent.click(screen.getByTestId(`handle-${submissionIds.norwegian}`));
    expect(await screen.findByText("The write failed.")).toBeTruthy();
    release();
    await screen.findByText("Marked as handled.");
    await waitFor(() => expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("5"));
    await waitFor(() => expect(rows()).toHaveLength(5));
  });

  it("an open submission in All keeps a handled state when a read from before the write answers", async () => {
    const stale = holdSnapshot((call) => call.method === "GET" && call.path === `${BASE}/forms/${formIds.contact}/submissions/${submissionIds.latest}`);
    const { host, queries } = openPage(`/forms/${formIds.contact}?show=all`, {}, stale.around);
    await openInbox();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-handle");
    const readsBefore = under(host, `/forms/${formIds.contact}/submissions/${submissionIds.latest}`).length;
    stale.hold(1);
    act(() => {
      void queries.invalidateQueries({ queryKey: ["forms", formIds.contact, "submission", submissionIds.latest] });
    });
    await waitFor(() => expect(under(host, `/forms/${formIds.contact}/submissions/${submissionIds.latest}`).length).toBeGreaterThan(readsBefore));
    fireEvent.click(within(detail).getByTestId("submission-handle"));
    await screen.findByText("Marked as handled.");
    await waitFor(() => expect(within(screen.getByTestId("submission-detail")).getByTestId("submission-unhandle")).toBeTruthy());
    stale.release();
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(within(screen.getByTestId("submission-detail")).getByTestId("submission-unhandle")).toBeTruthy();
    expect(screen.queryByTestId("submission-handle")).toBeNull();
  });
});

describe("the email part of the inbox", () => {
  it("shows a failed email in the list and the detail for each reason", async () => {
    const cases = [
      { reason: "noEmailSender", text: "No email sender is configured on this host" },
      { reason: "sendFailed", text: "Email delivery failed after multiple attempts" },
      { reason: "sendTimedOut", text: "The mail server timed out" },
    ];
    for (const item of cases) {
      openPage(`/forms/${formIds.contact}`, { emailFailure: item.reason, failedRecipients: item.reason === "sendFailed" ? 2 : null });
      await openInbox();
      const row = rowOf(submissionIds.latest);
      expect(within(row).getByTestId("row-email-failed").textContent).toContain("Email failed");
      expect(within(row).getByTestId("row-email-failed").querySelector("svg")).not.toBeNull();
      expect(within(rowOf(submissionIds.norwegian)).queryByTestId("row-email-failed")).toBeNull();
      fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
      const detail = await screen.findByTestId("submission-detail");
      const notice = await within(detail).findByTestId("submission-email-failure");
      expect(notice.getAttribute("data-reason")).toBe(item.reason);
      expect(notice.textContent).toContain(item.text);
      expect(notice.textContent).toContain("The submission is safely saved");
      if (item.reason === "sendFailed") expect(notice.textContent).toContain("2 recipients may not have received it.");
      else expect(notice.textContent).not.toContain("may not have received it");
      cleanup();
    }
    const nb = createI18n("nb");
    expect(nb.t("forms.email.failed.noEmailSender")).toContain("Innsendingen er trygt lagret");
    expect(nb.t("forms.row.emailFailed")).toBe("E-post feilet");
  });

  it("shows a notice beside recipients when the host has no email sender, and no recipients to someone without whole-form access", async () => {
    openPage(`/forms/${formIds.contact}/recipients`, { emailSender: false });
    expect(await screen.findByRole("textbox", { name: "Email addresses" })).toBeTruthy();
    expect(screen.getByTestId("forms-recipients-no-sender").textContent).toContain("Notification emails won't be sent until an email sender is configured on this host.");
    cleanup();

    openPage(`/forms/${formIds.contact}/recipients`);
    await screen.findByRole("textbox", { name: "Email addresses" });
    expect(screen.queryByTestId("forms-recipients-no-sender")).toBeNull();
    cleanup();

    openPage(`/forms/${formIds.volunteer}/recipients`, { emailSender: false });
    expect((await screen.findByTestId("forms-recipients-empty")).textContent).toContain("No recipients configured.");
    expect(screen.queryByTestId("forms-recipients-no-sender")).toBeNull();
    fireEvent.change(screen.getByRole("textbox", { name: "Email addresses" }), { target: { value: "first@example.com" } });
    fireEvent.click(screen.getByRole("button", { name: "Save recipients" }));
    expect(await screen.findByTestId("forms-recipients-no-sender")).toBeTruthy();
    cleanup();

    const closed = openPage(`/forms/${formIds.contact}/recipients`, { emailSender: false, localeLimited: true });
    expect(await screen.findByTestId("forms-recipients-closed")).toBeTruthy();
    expect(screen.queryByTestId("forms-recipients-no-sender")).toBeNull();
    expect(screen.queryByRole("textbox", { name: "Email addresses" })).toBeNull();
    expect(under(closed.host, `/forms/${formIds.contact}/recipients`)).toEqual([]);
  });
});
