// The Forms section (docs/spec/13-admin.md#forms) against the fake host: when it is there at all, the forms and their
// counts, who may open an inbox, export or change recipients, reading a submission safely, handling with Undo,
// deleting through the dry run, spam, recipients and the note on deleting a form.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { FakeAdmin, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { libraryHost } from "../testing/fixtures.js";
import { formIds, formsHost, submissionIds, type FormsOptions } from "../testing/formsFixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { EntryActionDialog } from "../src/pages/content/EntryActions.js";
import { axeViolations, fakeHost, renderAt, sizeWindow, type FakeHost, type Handler } from "./harness.js";

const BASE = "/api/authoring/v1";

let width = 1000;
beforeEach(() => {
  width = 1000;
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
const rowOf = (id: string) => screen.getByTestId(`open-${id}`).closest("tr")!;

async function openInbox(_host: FakeHost) {
  await screen.findByTestId("forms-submission-table");
  expect(rows().length).toBeGreaterThan(0);
}

describe("whether Forms is there", () => {
  it("shows the Forms section only on a host with the forms package, and the list with counts and links", async () => {
    const { host } = openPage("/forms");
    await screen.findByRole("heading", { level: 1, name: "Forms" });
    expect(await screen.findByTestId("forms-list")).toBeTruthy();
    expect(screen.getAllByRole("link", { name: "Forms" }).length).toBeGreaterThan(0);
    const contact = screen.getAllByTestId("form-row").find((el) => el.getAttribute("data-form") === formIds.contact)!;
    const contactRow = within(contact as HTMLElement);
    expect(contactRow.getByText("Contact us")).toBeTruthy();
    expect(contactRow.getByTestId("forms-unhandled").textContent).toContain("3 not handled");
    expect(contactRow.getByTestId("forms-submissions").textContent).toContain("4 submissions");
    expect(contactRow.getByTestId("forms-spam").textContent).toContain("1 in spam");
    expect(contactRow.getByRole("link", { name: "Contact us" }).getAttribute("href")).toBe(`/admin/forms/${formIds.contact}`);
    expect(contactRow.getByRole("link", { name: "Edit form: Contact us" }).getAttribute("href")).toBe(`/admin/entries/${formIds.contact}`);
    const deleted = screen.getAllByTestId("form-row").find((el) => el.getAttribute("data-form") === formIds.deleted);
    expect(deleted!.textContent).toContain("Old contact form");
    expect(deleted!.textContent).toContain("Deleted");
    expect(deleted!.textContent).toContain("This form was deleted. Its submissions stay readable until their time is out.");
    expect(within(deleted as HTMLElement).queryByRole("link", { name: /Edit form/ })).toBeNull();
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

  it("shows an empty list and the list's refusal", async () => {
    openPage("/forms", { empty: true });
    expect(await screen.findByText("No forms yet")).toBeTruthy();
    cleanup();
    openPage("/forms", { listFails: true });
    expect(await screen.findByText(/The forms couldn't be read/)).toBeTruthy();
  });
});

describe("who may read submissions", () => {
  it("keeps the forms and their numbers for someone without forms.readSubmissions, and says why the inbox is closed", async () => {
    const { host } = openPage("/forms", { noPermission: true });
    await screen.findByTestId("forms-list");
    const contact = screen.getAllByTestId("form-row").find((el) => el.getAttribute("data-form") === formIds.contact)!;
    expect(contact.textContent).toContain("3 not handled");
    expect(contact.textContent).toContain("4 submissions");
    expect(contact.textContent).toContain("Inbox closed.");
    const note = screen.getByTestId("forms-closed-note");
    expect(note.textContent).toContain("forms.readSubmissions");
    expect(note.textContent).toContain("Whoever runs the host adds it to a role in the configuration.");
    expect(within(contact).queryByRole("link", { name: "Open inbox: Contact us" })).toBeNull();
    expect(under(host, "/forms/").filter((c) => c.path.includes("/submissions"))).toEqual([]);
    expect(await axeViolations()).toEqual([]);
    cleanup();

    const direct = openPage(`/forms/${formIds.contact}`, { noPermission: true });
    expect(await screen.findByTestId("forms-closed")).toBeTruthy();
    expect(screen.getByRole("heading", { level: 1, name: "Contact us" })).toBeTruthy();
    expect(screen.getByTestId("forms-unhandled").textContent).toContain("3 not handled");
    expect(screen.queryByTestId("forms-submission-table")).toBeNull();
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
    await openInbox(host);
    expect(rows()).toHaveLength(3);
    expect(under(host, `/forms/${formIds.contact}/submissions`)[0]?.path).toContain("/forms/");
  });

  it("keeps the form but hides its counts and the whole-form actions for a grant limited to one language", async () => {
    const { host } = openPage("/forms", { localeLimited: true });
    await screen.findByTestId("forms-list");
    const contact = screen.getAllByTestId("form-row").find((el) => el.getAttribute("data-form") === formIds.contact)!;
    expect(contact.textContent).toContain("Counts are not shown with your access.");
    expect(contact.textContent).not.toContain("0 not handled");
    expect(contact.textContent).toContain("Your access covers some languages only.");
    cleanup();

    const inbox = openPage(`/forms/${formIds.contact}`, { localeLimited: true });
    await openInbox(inbox.host);
    expect(screen.getByTestId("forms-locales-note").textContent).toContain("Export and recipients need access to the whole form.");
    expect(screen.queryByTestId("forms-export")).toBeNull();
    expect(screen.queryByTestId("forms-tab-recipients")).toBeNull();
    // Only the unhandled English submissions: the Norwegian one, the handled one and spam aren't listed.
    expect(rows()).toHaveLength(2);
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
  it("opens on unhandled submissions newest first, filters handled and all through the address, and pages", async () => {
    const { host, router } = openPage(`/forms/${formIds.contact}`);
    await openInbox(host);
    expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.latest, submissionIds.norwegian, submissionIds.markup]);
    const first = under(host, `/forms/${formIds.contact}/submissions`)[0]!;
    expect(queryOf(first)).toMatchObject({ spam: "false", handled: "false" });
    expect(screen.getByTestId("forms-filter-unhandled").getAttribute("aria-pressed")).toBe("true");
    // The row says when it came, in which language, when it will be deleted, and its short id.
    const latest = rowOf(submissionIds.latest);
    expect(latest.textContent).toContain("English");
    expect(latest.textContent).toContain(`#${submissionIds.latest.slice(-8)}`);
    expect(latest.textContent).toContain("Deletes");
    expect(within(latest).getByTestId(`handle-${submissionIds.latest}`)).toBeTruthy();
    expect(await axeViolations()).toEqual([]);

    fireEvent.click(screen.getByTestId("forms-filter-handled"));
    await waitFor(() => expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.handled]));
    expect(router.state.location.search).toMatchObject({ show: "handled" });
    expect(queryOf(under(host, `/forms/${formIds.contact}/submissions`).at(-1)!)).toMatchObject({ spam: "false", handled: "true" });
    const handled = rowOf(submissionIds.handled);
    expect(handled.textContent).toContain("Handled by Nora Berg");
    expect(within(handled).getByTestId(`unhandle-${submissionIds.handled}`)).toBeTruthy();

    fireEvent.click(screen.getByTestId("forms-filter-all"));
    await waitFor(() => expect(rows()).toHaveLength(4));
    expect(queryOf(under(host, `/forms/${formIds.contact}/submissions`).at(-1)!)).not.toHaveProperty("handled");
    expect(screen.queryByTestId(`open-${submissionIds.spam}`)).toBeNull();
    cleanup();

    const paged = openPage(`/forms/${formIds.contact}`, { many: true });
    await openInbox(paged.host);
    expect(rows()).toHaveLength(20);
    fireEvent.click(screen.getByTestId("forms-more"));
    await waitFor(() => expect(rows()).toHaveLength(23));
    expect(queryOf(under(paged.host, `/forms/${formIds.contact}/submissions`).at(-1)!)).toHaveProperty("cursor");
    cleanup();

    openPage(`/forms/${formIds.contact}?show=handled`);
    await screen.findByTestId("forms-submission-table");
    expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.handled]);
  });

  it("keeps a deleted form's submissions listed under the title it kept", async () => {
    const { host } = openPage(`/forms/${formIds.deleted}`);
    await openInbox(host);
    expect(screen.getByRole("heading", { level: 1, name: "Old contact form" })).toBeTruthy();
    expect(screen.getByTestId("form-deleted-note").textContent).toContain("This form was deleted.");
    expect(rows().map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.old]);
    expect(screen.getByTestId("forms-unhandled").textContent).toContain("1 not handled");
    expect(screen.queryByTestId("forms-tab-recipients")).toBeNull();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.old}`));
    const detail = await screen.findByTestId("submission-detail");
    expect(await within(detail).findByText("Sent before the form was deleted.")).toBeTruthy();
  });

  it("opens one submission, shows its answers as text and links, and keeps no answer in the address or storage", async () => {
    const log = vi.spyOn(console, "log");
    const error = vi.spyOn(console, "error");
    openPage(`/forms/${formIds.contact}`);
    fireEvent.click(await screen.findByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByText("Hello! Is the reading room open on Sunday? We would like to visit.");
    expect(detail.textContent).toContain("Ada Lovelace");
    expect(detail.textContent).toContain("ada@example.com");
    expect(detail.textContent).toContain("Deletes");
    expect(within(detail).getByTestId("submission-delete-at").textContent).toMatch(/in \d+ (day|days|week|weeks)/);
    expect(document.location.href).not.toContain("ada@example.com");
    expect(document.location.href).not.toContain("Ada");
    expect(JSON.stringify(localStorage)).not.toContain("ada@example.com");
    expect(JSON.stringify(sessionStorage)).not.toContain("ada@example.com");
    expect(log.mock.calls.flat().join(" ")).not.toContain("ada@example.com");
    expect(error.mock.calls.flat().join(" ")).not.toContain("ada@example.com");
    cleanup();

    openPage(`/forms/${formIds.contact}`);
    fireEvent.click(await screen.findByTestId(`open-${submissionIds.markup}`));
    const markup = await screen.findByTestId("submission-detail");
    await waitFor(() => expect(markup.textContent).toContain("<img src=x onerror=alert(1)> <b>not bold</b> <script>alert(1)</script>"));
    expect(markup.querySelector("img, b, script")).toBeNull();
    expect(within(markup).queryAllByRole("link")).toEqual([]);
    expect(markup.textContent).toContain("https://example.com/info");
    expect(markup.textContent).toContain("Planning");
    cleanup();

    openPage(`/forms/${formIds.contact}`);
    fireEvent.click(await screen.findByTestId(`open-${submissionIds.norwegian}`));
    const norwegian = await screen.findByTestId("submission-detail");
    await within(norwegian).findByText("Norwegian Bokmål");
    expect(norwegian.textContent).toContain("Hei! Når er biblioteket åpent i påsken?");
    expect(norwegian.textContent).toContain("/tilbakemelding");
  });

  it("handles a submission with Undo in the unhandled list, and keeps the counts right without rereading the forms", async () => {
    const { host } = openPage(`/forms/${formIds.contact}`);
    await openInbox(host);
    expect(calls(host, "/forms").length).toBe(1);
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("3");
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    fireEvent.click(await within(detail).findByTestId("submission-handle"));
    const toast = await screen.findByTestId("toast");
    expect(toast.textContent).toContain("Marked as handled.");
    expect(under(host, `/forms/${formIds.contact}/submissions/handled`).at(-1)?.body).toEqual({
      submissions: [submissionIds.latest],
      handled: true,
    });
    await waitFor(() => expect(rows()).toHaveLength(2));
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("2");
    expect(calls(host, "/forms").length).toBe(1);
    expect(within(detail).getByTestId("submission-unhandle")).toBeTruthy();

    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(rows()).toHaveLength(3));
    expect(under(host, `/forms/${formIds.contact}/submissions/handled`).at(-1)?.body).toMatchObject({ handled: false });
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("3");
    expect(calls(host, "/forms").length).toBe(1);
    await screen.findByText("Marked as not handled.");

    // Handling from a row works the same way, and All shows who handled it.
    fireEvent.click(within(rowOf(submissionIds.latest)).getByTestId(`handle-${submissionIds.latest}`));
    await waitFor(() => expect(rows()).toHaveLength(2));
    fireEvent.click(screen.getByTestId("forms-filter-all"));
    await waitFor(() => expect(rows()).toHaveLength(4));
    expect(rowOf(submissionIds.latest).textContent).toContain("Handled by Ola Nordmann");
    expect(calls(host, "/forms").length).toBe(1);

    // Back on the list, the count followed the change from the cache, with no new list call.
    fireEvent.click(screen.getAllByRole("link", { name: "Forms" })[0]!);
    await screen.findByTestId("forms-list");
    const contact = screen.getAllByTestId("form-row").find((el) => el.getAttribute("data-form") === formIds.contact)!;
    expect(contact.textContent).toContain("2 not handled");
    expect(contact.textContent).toContain("4 submissions");
    expect(calls(host, "/forms").length).toBe(1);
  });

  it("deletes through the dry run and its confirm token, says how many, keeps counts right and moves focus", async () => {
    const { host } = openPage(`/forms/${formIds.contact}`);
    await openInbox(host);
    expect(calls(host, "/forms").length).toBe(1);
    fireEvent.click(screen.getByTestId(`delete-${submissionIds.latest}`));
    const dialog = await screen.findByTestId("delete-submission-dialog");
    await within(dialog).findByText("This permanently deletes 1 submission. It can't be undone.");
    const dry = under(host, `/forms/${formIds.contact}/submissions/delete`).find((c) => c.path.includes("dryRun=true"));
    expect(dry?.body).toEqual({ submissions: [submissionIds.latest] });
    const confirm = within(dialog).getByTestId("delete-submission-confirm") as HTMLButtonElement;
    await waitFor(() => expect(confirm.disabled).toBe(false));
    expect(confirm.textContent).toBe("Delete submission");
    fireEvent.click(confirm);
    await screen.findByText("Submission deleted.");
    await waitFor(() => expect(rows()).toHaveLength(2));
    const real = under(host, `/forms/${formIds.contact}/submissions/delete`).find((c) => !c.path.includes("dryRun=true"));
    expect(real?.confirmToken).toBe("ct_delete_1");
    expect(real?.body).toEqual({ submissions: [submissionIds.latest] });
    expect(screen.getByTestId("forms-tab-inbox-count").textContent).toBe("2");
    expect(calls(host, "/forms").length).toBe(1);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId(`open-${submissionIds.norwegian}`)));
    expect(screen.queryByTestId("delete-submission-dialog")).toBeNull();
  });

  it("says clearly when a colleague handled or deleted a submission meanwhile, without a problem notice", async () => {
    const first = openPage(`/forms/${formIds.contact}`, {}, (inner) => (call) =>
      call.method === "POST" && call.path.includes("/submissions/handled") && (call.body as { handled?: boolean })?.handled === true
        ? { status: 200, body: { form: formIds.contact, submissions: [], changed: 0 } }
        : inner(call),
    );
    await openInbox(first.host);
    fireEvent.click(within(rowOf(submissionIds.latest)).getByTestId(`handle-${submissionIds.latest}`));
    await screen.findByText("Someone else has already handled it.");
    expect(screen.queryByText("Something went wrong")).toBeNull();
    expect(document.querySelector('[data-testid="toast"]')?.textContent).toContain("Someone else has already handled it.");
    expect(document.querySelector(".notice-danger")).toBeNull();
    cleanup();

    const gone = openPage(`/forms/${formIds.contact}`, { submissionGone: true });
    await openInbox(gone.host);
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const detail = await screen.findByTestId("submission-detail");
    await within(detail).findByTestId("submission-gone");
    expect(detail.textContent).toContain("This submission is no longer there");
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
    await openInbox(deleted.host);
    fireEvent.click(screen.getByTestId(`delete-${submissionIds.latest}`));
    await screen.findByText("Someone else has already deleted it.");
    await waitFor(() => expect(rows()).toHaveLength(2));
    expect(screen.queryByTestId("delete-submission-dialog")).toBeNull();
    expect(document.querySelector(".notice-danger")).toBeNull();
  });

  it("lists spam in its own folder and moves a submission out of it with Not spam", async () => {
    const { host } = openPage(`/forms/${formIds.contact}/spam`);
    const table = await screen.findByTestId("forms-submission-table");
    expect(within(table).getAllByTestId("submission-row").map((row) => row.getAttribute("data-submission"))).toEqual([submissionIds.spam]);
    expect(queryOf(under(host, `/forms/${formIds.contact}/submissions`)[0]!)).toMatchObject({ spam: "true" });
    expect(screen.getByTestId("forms-tab-spam-count").textContent).toBe("1");
    expect(calls(host, "/forms").length).toBe(1);
    fireEvent.click(screen.getByTestId(`not-spam-${submissionIds.spam}`));
    await screen.findByText("Moved out of spam.");
    await waitFor(() => expect(screen.queryByTestId("forms-submission-table")).toBeNull());
    expect(under(host, `/forms/${formIds.contact}/submissions/spam`).at(-1)?.body).toEqual({ submissions: [submissionIds.spam], spam: false });
    expect(screen.getByTestId("forms-tab-spam-count").textContent).toBe("0");
    expect(calls(host, "/forms").length).toBe(1);
    fireEvent.click(screen.getByTestId("forms-tab-inbox"));
    await screen.findByTestId("forms-submission-table");
    await screen.findByTestId(`open-${submissionIds.spam}`);
  });

  it("exports the list as a CSV file through the session's own call", async () => {
    const created: Blob[] = [];
    const saved: string[] = [];
    vi.spyOn(URL, "createObjectURL").mockImplementation((blob) => {
      created.push(blob as Blob);
      return "blob:export";
    });
    vi.spyOn(URL, "revokeObjectURL").mockImplementation(() => {});
    const click = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      saved.push(this.download);
    });
    const { host } = openPage(`/forms/${formIds.contact}`);
    await openInbox(host);
    fireEvent.click(screen.getByTestId("forms-export"));
    await screen.findByText("The export was downloaded.");
    expect(under(host, `/forms/${formIds.contact}/submissions/export`).at(-1)?.path).toContain("spam=false");
    expect(saved).toEqual([`form-${formIds.contact}.csv`]);
    expect(await created[0]!.text()).toContain("Ada Lovelace");
    expect(click).toHaveBeenCalled();
    cleanup();

    vi.restoreAllMocks();
    vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockImplementation(() => width);
    const spam = openPage(`/forms/${formIds.contact}/spam`);
    await screen.findByTestId("forms-submission-table");
    vi.spyOn(URL, "createObjectURL").mockReturnValue("blob:spam");
    vi.spyOn(URL, "revokeObjectURL").mockImplementation(() => {});
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    fireEvent.click(screen.getByTestId("forms-export"));
    await waitFor(() => expect(under(spam.host, `/forms/${formIds.contact}/submissions/export`).length).toBe(1));
    expect(under(spam.host, `/forms/${formIds.contact}/submissions/export`).at(-1)?.path).toContain("spam=true");
  });
});

describe("recipients", () => {
  it("reads, saves and clears the recipients, and shows the core's refusal", async () => {
    const { host } = openPage(`/forms/${formIds.contact}/recipients`);
    const box = (await screen.findByRole("textbox", { name: "Email addresses" })) as HTMLTextAreaElement;
    expect(box.value).toBe("owner@example.com\nbackup@example.com");
    fireEvent.change(box, { target: { value: "new@example.com\n\nsecond@example.com\n" } });
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    await screen.findByText("Recipients saved: 2 addresses.");
    expect(under(host, `/forms/${formIds.contact}/recipients`).find((c) => c.method === "PUT")?.body).toEqual({
      recipients: ["new@example.com", "second@example.com"],
    });

    fireEvent.change(box, { target: { value: "not-an-address" } });
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    await screen.findByText("A plain email address of at most 254 characters is needed.");
    expect(document.querySelector(".notice-danger")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);

    fireEvent.change(box, { target: { value: "" } });
    fireEvent.click(screen.getByTestId("forms-recipients-save"));
    await screen.findByText("Recipients saved: 0 addresses.");
    expect(under(host, `/forms/${formIds.contact}/recipients`).at(-1)?.body).toEqual({ recipients: [] });
  });
});

describe("deleting a form", () => {
  it("says how many submissions there are and that they stay readable until their time is out", async () => {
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
    expect(note.textContent).toContain("This form has 5 submissions.");
    expect(note.textContent).toContain("1 of them is in spam.");
    expect(note.textContent).toContain("They stay readable in the Forms section under the form's title until their time is out.");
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
  it("opens one submission in a dialog over the list", async () => {
    width = 600;
    openPage(`/forms/${formIds.contact}`);
    await screen.findByTestId("forms-submission-table");
    expect(screen.queryByTestId("submission-detail")).toBeNull();
    fireEvent.click(screen.getByTestId(`open-${submissionIds.latest}`));
    const dialog = await screen.findByRole("dialog");
    expect(within(dialog).getByTestId("submission-detail")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});
