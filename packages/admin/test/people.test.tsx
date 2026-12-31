import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { keepPeopleIntent, takePeopleIntent } from "../src/pages/peopleIntent.js";
import { peopleHost as libraryPeople } from "../testing/fixtures.js";
import { accessOf, axeViolations, fakeHost, problem, renderAt, sizeWindow, type Call, type Json } from "./harness.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(cleanup);

const BASE = "/api/authoring/v1";
const OLA = "ola@example.com";
const PEOPLE_OPS = ["users.list", "users.invite", "users.recover", "users.setRoles", "users.disable", "users.enable", "users.delete", "users.revokeInvitation", "roles.list"];

function user(id: string, over: { [key: string]: Json } = {}): Json {
  return {
    id,
    email: id,
    name: null,
    state: "active",
    roles: [],
    signIn: { passkeys: 1, password: false, providers: [] },
    createdAt: "2026-11-01T10:00:00Z",
    lastSignInAt: "2026-11-28T10:00:00Z",
    invitedAt: "2026-11-01T10:00:00Z",
    disabledAt: null,
    ...over,
  };
}

const KARI = user("kari@example.com", {
  name: "Kari Nordmann",
  state: "invited",
  roles: [
    { role: "editor", source: "configuration" },
    { role: "author", source: "assigned" },
  ],
  signIn: { passkeys: 0, password: false, providers: [] },
  lastSignInAt: null,
  invitationExpiresAt: "2099-12-06T10:00:00Z",
});
const PER = user("per@example.com", {
  name: "Per Hansen",
  roles: [
    { role: "admin", source: "assigned" },
    { role: "viewer", source: "provider:corp", sourceName: "Corp SSO" },
  ],
  signIn: { passkeys: 2, password: true, providers: ["https://login.example.com"], providerNames: ["Corp SSO"] },
});
const ROLES: Json = {
  items: [
    { name: "admin", permissions: ["*"], source: "builtIn" },
    { name: "editor", permissions: ["content.read", "content.write", "content.publish"], source: "builtIn" },
    { name: "author", permissions: ["content.read", "content.write"], source: "builtIn" },
    { name: "viewer", permissions: ["content.read"], source: "builtIn" },
  ],
};

function peopleHost(handle: (call: Call) => { status: number; body: Json; headers?: { [name: string]: string } } | undefined = () => undefined, access = accessOf({ operations: [...(accessOf()["operations"] as string[]), ...PEOPLE_OPS], permissions: ["content.read", "users.manage", "roles.manage"] })) {
  return fakeHost((call) => {
    const answer = handle(call);
    if (answer) return answer;
    const url = new URL(call.path, "https://cms.example.com");
    if (url.pathname === `${BASE}/access`) return { status: 200, body: access };
    if (url.pathname === `${BASE}/roles`) return { status: 200, body: ROLES };
    const one = [KARI, PER].find((u) => url.pathname === `${BASE}/users/${encodeURIComponent((u as { id: string }).id)}`);
    if (one && call.method === "GET") return { status: 200, body: one };
    if (url.pathname === `${BASE}/users` && call.method === "GET") {
      if (url.searchParams.get("after") === "per@example.com") return { status: 200, body: { items: [user("zoe@example.com", { name: "Zoe" })], next: null } };
      return { status: 200, body: { items: [KARI, PER], next: "per@example.com" } };
    }
    return undefined;
  });
}

/** Opens someone's page from the list. */
async function openPerson(name: string) {
  if (screen.queryByRole("heading", { level: 1, name: new RegExp(`^${name}`) })) return;
  fireEvent.click(await screen.findByRole("link", { name }));
  await screen.findByRole("heading", { level: 1, name: new RegExp(`^${name}`) });
  await screen.findByTestId("person-facts");
}

const act = async (kind: string) => fireEvent.click(await screen.findByTestId(`person-${kind}`));

describe("what disabling ends", () => {
  it("names only the counts that aren't zero", async () => {
    const { revokesText } = await import("../src/pages/PeopleDialogs.js");
    const { createI18n } = await import("../src/i18n/i18n.js");
    const en = createI18n("en");
    expect(revokesText({ sessions: 2, tokens: 0, connections: 0 }, en)).toBe("This ends 2 sessions.");
    expect(revokesText({ sessions: 1, tokens: 3, connections: 0 }, en)).toBe("This ends 1 session and revokes 3 tokens.");
    expect(revokesText({ sessions: 0, tokens: 0, connections: 0 }, en)).toBe("They have no open sessions, tokens or app connections to end.");
    expect(revokesText({ sessions: 0, tokens: 1, connections: 2 }, createI18n("nb"))).toBe("Dette trekker tilbake 1 token og avslutter 2 app-tilkoblinger.");
  });
});

describe("the last role manager's refusal", () => {
  it("reads right for new roles, a disable and a deletion, in both languages", async () => {
    const { AroniaError } = await import("@aronia-cms/client");
    const { describeProblem } = await import("../src/api.js");
    const { createI18n } = await import("../src/i18n/i18n.js");
    const refusal = new AroniaError({
      title: "Refused",
      status: 403,
      code: "refused",
      reason: "lastRoleManager",
      detail: "bert@example.com is the last who can give roles: nobody else who has signed in holds roles.manage through stored roles.",
      hint: null,
      fix: null,
      errors: [],
    });
    expect(describeProblem(refusal, createI18n("en"))).toMatchObject({
      title: "At least one person must be able to manage roles",
      message: "This user is the last person who can manage roles and must keep that permission.",
      hint: "Assign a role-management role to another active user first.",
      reason: "lastRoleManager",
    });
    expect(describeProblem(refusal, createI18n("nb"))).toMatchObject({
      title: "Minst én person må kunne administrere roller",
      message: "Denne brukeren er den siste som kan administrere roller, og må beholde den tillatelsen.",
    });
  });
});

describe("People", () => {
  it("lists people with state, roles and where they come from, sign-in methods and last sign-in, searched, filtered and paged", async () => {
    const fake = peopleHost();
    renderAt("/admin/people", fake);
    expect(await screen.findByRole("heading", { level: 1, name: "People" })).toBeTruthy();
    const table = await screen.findByTestId("people-list");
    const kari = within(table).getByText("Kari Nordmann").closest("tr")!;
    expect(kari.textContent).toContain("Invited");
    expect(kari.textContent).toContain("Editorfrom configuration");
    expect(kari.textContent).toContain("Author");
    expect(kari.textContent).toContain("None");
    expect(kari.textContent).toMatch(/Invitation open until/);
    const per = within(table).getByText("Per Hansen").closest("tr")!;
    expect(per.textContent).toContain("Administrator");
    // Providers by the names the core gives them (a configured display name).
    expect(per.textContent).toContain("Viewerfrom Corp SSO");
    expect(per.textContent).toContain("2 passkeys, a password, and Corp SSO");
    expect(screen.getByTestId("list-count").textContent).toBe("The first 2 people");
    expect(await axeViolations()).toEqual([]);

    fireEvent.click(screen.getByRole("button", { name: "Show more" }));
    expect(await within(table).findByText("Zoe")).toBeTruthy();
    expect(screen.getByTestId("list-count").textContent).toBe("3 people");

    fireEvent.change(screen.getByRole("searchbox", { name: "Search people" }), { target: { value: "nordmann" } });
    await waitFor(() => expect(fake.calls.some((c) => c.method === "GET" && c.path.includes("q=nordmann"))).toBe(true));

    fireEvent.click(within(screen.getByTestId("list-panel")).getByRole("radio", { name: "Disabled" }));
    await waitFor(() => expect(fake.calls.some((c) => c.method === "GET" && c.path.includes("state=disabled") && c.path.includes("q=nordmann"))).toBe(true));
  });

  it("keeps the search and the state in the address, for Back and a reload", async () => {
    const fake = peopleHost();
    const { router } = renderAt("/admin/people?q=per&state=active", fake);
    expect(((await screen.findByRole("searchbox", { name: "Search people" })) as HTMLInputElement).value).toBe("per");
    expect((screen.getByRole("radio", { name: "Active" }) as HTMLInputElement).checked).toBe(true);
    await waitFor(() => expect(fake.calls.some((c) => c.path.includes("q=per") && c.path.includes("state=active"))).toBe(true));
    fireEvent.click(screen.getByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(router.state.location.search).toEqual({}));
  });

  it("opens one person: what they hold, the main action in the bar, and the way back", async () => {
    renderAt("/admin/people/per%40example.com", peopleHost(undefined, accessOf({ operations: [...(accessOf()["operations"] as string[]), ...PEOPLE_OPS], permissions: ["users.manage", "tokens.manage"] })));
    expect(await screen.findByRole("heading", { level: 1, name: "Per Hansen Active" })).toBeTruthy();
    expect(document.title).toContain("Per Hansen");
    expect(screen.getByTestId("person-facts").textContent).toContain("2 passkeys, a password, and Corp SSO");
    expect(within(screen.getByTestId("bar")).getByRole("button", { name: "Set roles…" })).toBeTruthy();
    expect(screen.getAllByRole("heading", { level: 1 })).toHaveLength(1);
    expect(within(screen.getByRole("navigation", { name: "People sections" })).getByRole("link", { name: "People" }).getAttribute("aria-current")).toBe("page");
    const steps = screen.getByTestId("breadcrumbs");
    expect(steps.textContent).toContain("Per Hansen");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(steps).getByRole("link", { name: "People" }));
    expect(await screen.findByTestId("people-list")).toBeTruthy();
  });

  it("goes back to the list with its search and state", async () => {
    renderAt("/admin/people?q=per&state=active", peopleHost());
    fireEvent.click(await screen.findByRole("link", { name: "Per Hansen" }));
    await screen.findByRole("heading", { level: 1, name: /Per Hansen/ });
    expect(within(screen.getByTestId("breadcrumbs")).getByRole("link", { name: "People" }).getAttribute("href")).toBe("/admin/people?q=per&state=active");
  });

  it("doesn't say where edits go, and the tab's request is there again on the next page with content", async () => {
    sessionStorage.setItem("aronia:working-in", "cs_1");
    const writer = accessOf({ operations: [...(accessOf()["operations"] as string[]), ...PEOPLE_OPS, "entries.update"], permissions: ["users.manage"] });
    renderAt("/admin/people", peopleHost((call) => (call.path === `${BASE}/changesets/cs_1` ? { status: 200, body: { id: "cs_1", title: "Spring", state: "open", kind: "user", entries: [] } } : undefined), writer));
    await screen.findByTestId("people-list");
    expect(screen.queryByTestId("working-in")).toBeNull();
    expect(document.querySelector(".app")?.getAttribute("data-layer")).toBe("shared");
    fireEvent.click(screen.getByRole("tab", { name: /^Today/ }));
    fireEvent.click(await screen.findByRole("link", { name: /requests/i }));
    expect((await screen.findByTestId("working-in")).dataset["changeset"]).toBe("cs_1");
  });

  it("offers what fits the person's state and the permissions held", async () => {
    const { personActions } = await import("../src/pages/People.js");
    const access = accessOf({ operations: PEOPLE_OPS, permissions: ["users.manage"] }) as never;
    expect([...personActions({ state: "active" }, access)]).toEqual(["roles", "recover", "disable", "delete"]);
    expect([...personActions({ state: "invited", invitationExpiresAt: "2099-01-01T00:00:00Z" }, access)]).toEqual(["roles", "resend", "revoke", "disable", "delete"]);
    expect([...personActions({ state: "invited" }, access)]).toEqual(["roles", "resend", "disable", "delete"]);
    expect([...personActions({ state: "disabled" }, access)]).toEqual(["enable", "delete"]);
    expect([...personActions({ state: "active" }, accessOf({ operations: ["users.list"] }) as never)]).toEqual([]);
  });

  it("says that somebody isn't here, with nothing to try again", async () => {
    renderAt("/admin/people/nobody%40example.com", fakeHost(libraryPeople()));
    expect((await screen.findByTestId("document-empty")).textContent).toContain("There is no such person here");
    expect(document.body.textContent).not.toContain("users.list");
    expect(screen.getByRole("heading", { level: 1, name: "Person" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Try again" })).toBeNull();
  });

  it("tries again after a failed read", async () => {
    let down = true;
    const fake = peopleHost((call) => (down && call.path.startsWith(`${BASE}/users?`) ? problem(503, "unavailable", null as never, "The database is away.", null as never) : undefined));
    renderAt("/admin/people", fake);
    const again = await screen.findByRole("button", { name: "Try again" });
    down = false;
    fireEvent.click(again);
    expect(await screen.findByTestId("people-list")).toBeTruthy();
  });

  it("has everyone's connected apps beside the people, for whoever has tokens.manage", async () => {
    const fake = fakeHost(libraryPeople({ connections: true }));
    renderAt("/admin/people", fake);
    const tabs = await screen.findByRole("navigation", { name: "People sections" });
    fireEvent.click(within(tabs).getByRole("link", { name: "Connected apps" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Connected apps" })).toBeTruthy();
    expect(await screen.findAllByText("kari@example.com")).toHaveLength(1);
    expect(fake.calls.some((c) => c.path.startsWith(`${BASE}/connections?`) && c.path.includes("all=true"))).toBe(true);
    cleanup();
    // tokens.manage alone: the section opens on them, and the people are refused nowhere.
    const alone = fakeHost((call) => (call.path === `${BASE}/access` ? { status: 200, body: accessOf({ permissions: ["content.read", "tokens.manage"] }) } : libraryPeople({ connections: true })(call)));
    renderAt("/admin/people", alone);
    expect(await screen.findByRole("heading", { level: 1, name: "Connected apps" })).toBeTruthy();
    expect(screen.queryByRole("navigation", { name: "People sections" })).toBeNull();
    expect(within(screen.getByTestId("breadcrumbs")).queryByRole("link")).toBeNull();
    expect(alone.calls.some((c) => c.path.startsWith(`${BASE}/users`))).toBe(false);
    cleanup();
    renderAt("/admin/people/connections", peopleHost(undefined, accessOf({ permissions: ["users.manage"] })));
    expect((await screen.findByTestId("document-empty")).textContent).toContain("You can't see everyone's connected apps here");
  });

  it("is in the navigation only for people who manage users (users.list needs it)", async () => {
    renderAt("/admin/", peopleHost(undefined, accessOf({ permissions: ["content.read", "content.write"] })));
    const nav = await screen.findByTestId("panel");
    await waitFor(() => expect(within(nav).getAllByRole("link").map((a) => a.textContent)).toContain("All requests"));
    expect(within(nav).queryByRole("link", { name: "People" })).toBeNull();
    cleanup();
    // roles.manage alone: users.list would refuse, so no section (roles are set through the API and CLI).
    renderAt("/admin/", peopleHost(undefined, accessOf({ permissions: ["content.read", "roles.manage"] })));
    const nav2 = await screen.findByTestId("panel");
    await waitFor(() => expect(within(nav2).getAllByRole("link").map((a) => a.textContent)).toContain("All requests"));
    expect(within(nav2).queryByRole("link", { name: "People" })).toBeNull();
    cleanup();
    renderAt("/admin/", peopleHost(undefined, accessOf({ permissions: ["content.read", "users.manage"] })));
    const nav3 = await screen.findByTestId("panel");
    await waitFor(() => expect(within(nav3).getAllByRole("link").map((a) => a.textContent)).toContain("People"));
  });

  it("invites someone with roles and the email's language, with an idempotency key, and says so", async () => {
    const fake = peopleHost((call) =>
      call.method === "POST" && call.path === `${BASE}/users` ? { status: 201, body: { user: user("anne@example.com", { state: "invited" }), sentTo: "anne@example.com", expiresAt: "2026-12-06T10:00:00Z" } } : undefined,
    );
    renderAt("/admin/people", fake);
    fireEvent.click(await screen.findByTestId("people-invite"));
    const dialog = await screen.findByTestId("invite-dialog");
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Email" }), { target: { value: "anne@example.com" } });
    fireEvent.click(within(dialog).getByRole("button", { name: /Language of the email/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Norwegian Bokmål" }));
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: /Editor/ }));
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("invite-confirm"));
    await waitFor(() => expect(fake.calls.find((c) => c.method === "POST" && c.path === `${BASE}/users`)?.body).toEqual({ email: "anne@example.com", roles: ["editor"], language: "nb" }));
    expect(fake.calls.find((c) => c.method === "POST" && c.path === `${BASE}/users`)?.idempotencyKey).toBeTruthy();
    expect((await screen.findByTestId("document-said")).textContent).toBe("Invitation sent to anne@example.com in Norwegian Bokmål.");
    expect(screen.getByTestId("document-status").textContent).toContain("Invitation sent");
  });

  it("sets roles with configuration and provider roles read-only, and shows the core's refusal", async () => {
    let refuse = true;
    const fake = peopleHost((call) => {
      if (call.method !== "PUT") return undefined;
      if (refuse) return problem(403, "forbidden", "ownUser", "You can't take roles.manage away from yourself: nobody might be left to give it back.", "Ask another administrator.");
      return { status: 200, body: PER };
    });
    renderAt("/admin/people", fake);
    await openPerson("Per Hansen");
    await act("roles");
    const dialog = await screen.findByTestId("roles-dialog");
    expect(within(dialog).getByTestId("roles-fixed").textContent).toContain("Viewer (from Corp SSO)");
    expect((within(dialog).getByRole("checkbox", { name: /Administrator/ }) as HTMLInputElement).checked).toBe(true);
    // A role held otherwise is checked and read-only, with where it comes from as its description.
    const viewer = within(dialog).getByRole("checkbox", { name: /Viewer/ }) as HTMLInputElement;
    expect(viewer.checked).toBe(true);
    expect(viewer.disabled).toBe(true);
    expect(document.getElementById(viewer.getAttribute("aria-describedby")!)?.textContent?.trim()).toBe("from Corp SSO");
    expect(within(dialog).getAllByTestId("role-held").map((e) => e.textContent?.trim())).toEqual(["from Corp SSO"]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("checkbox", { name: /Administrator/ }));
    fireEvent.click(within(dialog).getByRole("checkbox", { name: /Editor/ }));
    fireEvent.click(within(dialog).getByTestId("roles-save"));
    await waitFor(() => expect(fake.calls.find((c) => c.method === "PUT")?.body).toEqual({ roles: ["editor"], grants: [] }));
    // The admin's own words for the refusal, not the core's (which name the permission).
    expect(await within(dialog).findByText(/This would remove your own access or ability to manage roles/)).toBeTruthy();
    expect(within(dialog).queryByText(/roles\.manage/)).toBeNull();
    refuse = false;
    fireEvent.click(within(dialog).getByTestId("roles-save"));
    expect((await screen.findByTestId("document-said")).textContent).toBe("Roles saved for Per Hansen.");
  });

  it("shows each grant's limits and gives a grant limited to a page's subtree, showing the core's refusal (M21-B)", async () => {
    const BLOG = "0195f3b0-0000-7000-8000-0000000000b1";
    const SIRI = user("siri@example.com", { name: "Siri Dahl", roles: [{ role: "viewer", source: "assigned" }, { role: "editor", source: "assigned", limits: { site: "main", types: ["author"] } }] });
    let refuse = true;
    const fake = peopleHost((call) => {
      const url = new URL(call.path, "https://cms.example.com");
      if (url.pathname === `${BASE}/users` && call.method === "GET") return { status: 200, body: { items: [SIRI], next: null } };
      if (url.pathname === `${BASE}/users/siri%40example.com` && call.method === "GET") return { status: 200, body: SIRI };
      if (url.pathname === `${BASE}/sites/main/tree`)
        return { status: 200, body: { site: "main", changeset: null, items: [{ id: BLOG, type: "landingPage", locale: "en", title: "Blog", status: "published", statuses: [], locales: ["en"], parent: null, url: "/blog", updatedAt: "2026-11-01T10:00:00Z", depth: 0, hasChildren: false, moved: false }], next: null } };
      if (url.pathname === `${BASE}/entries/${BLOG}`) return { status: 200, body: { id: BLOG, type: "landingPage", locale: "en", sys: { title: "Blog" }, fields: {} } };
      if (call.method !== "PUT") return undefined;
      if (refuse) return problem(403, "refused", "missingPermission", "'users.setRoles' needs a grant of yours that covers 'content.write' under the page.", "Give only what your own grants cover.");
      return { status: 200, body: SIRI };
    });
    renderAt("/admin/people", fake);
    const row = (await screen.findByText("Siri Dahl")).closest("tr")!;
    await waitFor(() => expect(row.textContent).toContain("Editorin main, for author"));
    await openPerson("Siri Dahl");
    await act("roles");
    const dialog = await screen.findByTestId("roles-dialog");
    // The limited grant is listed apart; the Editor checkbox (the role everywhere) isn't checked.
    expect((within(dialog).getByRole("checkbox", { name: /^Editor/ }) as HTMLInputElement).checked).toBe(false);
    expect(within(dialog).getAllByTestId("grant-item").map((e) => e.textContent)).toEqual([expect.stringContaining("in main, for author")]);
    // An author under the blog page.
    fireEvent.click(within(dialog).getByRole("button", { name: /\bRole\b/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Author" }));
    fireEvent.click(within(dialog).getByRole("button", { name: /Under the page/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Blog" }));
    fireEvent.click(within(dialog).getByTestId("grant-add"));
    await waitFor(() => expect(within(dialog).getAllByTestId("grant-item")).toHaveLength(2));
    expect(within(dialog).getAllByTestId("grant-item")[1]!.textContent).toContain("in main, under Blog");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("roles-save"));
    await waitFor(() =>
      expect(fake.calls.find((c) => c.method === "PUT")?.body).toEqual({
        roles: ["viewer"],
        grants: [{ role: "editor", site: "main", types: ["author"] }, { role: "author", site: "main", subtree: BLOG }],
      }),
    );
    // The core decides what may be given: its refusal shows in the dialog.
    expect(await within(dialog).findByRole("alert")).toBeTruthy();
    // Removing the first grant and saving again sends the rest.
    refuse = false;
    fireEvent.click(within(dialog).getAllByTestId("grant-remove")[0]!);
    fireEvent.click(within(dialog).getByTestId("roles-save"));
    await waitFor(() => expect(fake.calls.filter((c) => c.method === "PUT").at(-1)?.body).toEqual({ roles: ["viewer"], grants: [{ role: "author", site: "main", subtree: BLOG }] }));
    expect((await screen.findByTestId("document-said")).textContent).toBe("Roles saved for Siri Dahl.");
  });

  it("disables after a dry run that says what it revokes, with the dry run's token", async () => {
    const fake = peopleHost((call) =>
      call.path === `${BASE}/users/per%40example.com/disable?dryRun=true` || call.path === `${BASE}/users/per@example.com/disable?dryRun=true`
        ? { status: 200, body: { user: PER, tokens: 3, connections: 1, sessions: 2 }, headers: { "aronia-confirm-token": "ct_disable" } }
        : call.method === "POST" && call.path.includes("/disable")
          ? { status: 200, body: { user: { ...(PER as object), state: "disabled" }, tokens: 3, connections: 1, sessions: 2 } }
          : undefined,
    );
    renderAt("/admin/people", fake);
    await openPerson("Per Hansen");
    await act("disable");
    const dialog = await screen.findByTestId("disable-dialog");
    expect((await within(dialog).findByTestId("disable-revokes")).textContent).toBe("This ends 2 sessions, revokes 3 tokens, and ends 1 app connection.");
    expect(dialog.getAttribute("role")).toBe("alertdialog");
    fireEvent.click(within(dialog).getByTestId("disable-confirm"));
    await waitFor(() => expect(fake.calls.find((c) => c.method === "POST" && c.path.endsWith("/disable"))?.confirmToken).toBe("ct_disable"));
    expect((await screen.findByTestId("document-said")).textContent).toBe("Per Hansen is disabled.");
    // The button that was pressed is gone.
    await waitFor(() => expect(document.activeElement?.tagName).toBe("H1"));
  });

  it("deletes with the dry run's token, and resends or revokes a pending invitation", async () => {
    const fake = peopleHost((call) => {
      if (call.path.endsWith("/delete?dryRun=true")) return { status: 200, body: { user: "kari@example.com" }, headers: { "aronia-confirm-token": "ct_delete" } };
      if (call.method === "POST" && call.path.endsWith("/delete")) return { status: 200, body: { user: "kari@example.com" } };
      if (call.method === "POST" && call.path.endsWith("/invitation/revoke")) return { status: 200, body: KARI };
      if (call.method === "POST" && call.path === `${BASE}/users`) return { status: 201, body: { user: KARI, sentTo: "kari@example.com", expiresAt: "2026-12-06T10:00:00Z" } };
      return undefined;
    });
    renderAt("/admin/people", fake);
    await openPerson("Kari Nordmann");
    await act("resend");
    fireEvent.click(within(await screen.findByTestId("resend-dialog")).getByTestId("resend-confirm"));
    await waitFor(() => expect(fake.calls.find((c) => c.method === "POST" && c.path === `${BASE}/users`)?.body).toEqual({ email: "kari@example.com" }));
    expect((await screen.findByTestId("document-said")).textContent).toBe("Sent a new invitation to kari@example.com.");

    await openPerson("Kari Nordmann");
    await act("revoke");
    fireEvent.click(within(await screen.findByTestId("revoke-dialog")).getByTestId("revoke-confirm"));
    await waitFor(() => expect(screen.getByTestId("document-said").textContent).toBe("The invitation to Kari Nordmann is revoked."));

    await openPerson("Kari Nordmann");
    await act("delete");
    const dialog = await screen.findByTestId("delete-dialog");
    await waitFor(() => expect((within(dialog).getByTestId("delete-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("delete-confirm"));
    await waitFor(() => expect(fake.calls.find((c) => c.method === "POST" && c.path.endsWith("/delete"))?.confirmToken).toBe("ct_delete"));
    await waitFor(() => expect(screen.getByTestId("document-said").textContent).toBe("Kari Nordmann is deleted."));
    expect(screen.getByTestId("people-list")).toBeTruthy();
  });

  it("invites with a link to share: the dry run's confirm token, then the link shown once, copied, and said on closing", async () => {
    const link = "https://cms.example.com/auth/invitation?token=inv_abc123";
    const fake = peopleHost((call) => {
      if (call.method !== "POST" || !call.path.startsWith(`${BASE}/users`) || call.path.includes("/users/")) return undefined;
      const body = { user: user("anne@example.com", { state: "invited" }), sentTo: null, expiresAt: "2099-12-13T10:00:00Z" };
      return call.path.endsWith("?dryRun=true") ? { status: 200, body: { ...body, link: null }, headers: { "aronia-confirm-token": "ct_invite" } } : { status: 201, body: { ...body, link } };
    });
    const writeText = vi.fn(() => Promise.resolve());
    Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true });
    renderAt("/admin/people", fake);
    fireEvent.click(await screen.findByTestId("people-invite"));
    const dialog = await screen.findByTestId("invite-dialog");
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Email" }), { target: { value: "anne@example.com" } });
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Name (optional)" }), { target: { value: "Anne Larsen" } });
    fireEvent.click(within(dialog).getByRole("radio", { name: /Get a link to share/ }));
    expect(within(dialog).getByTestId("invite-confirm").textContent).toBe("Get link");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("invite-confirm"));
    const url = (await within(dialog).findByTestId("handed-link-url")) as HTMLInputElement;
    expect(url.value).toBe(link);
    expect(url.readOnly).toBe(true);
    const posts = fake.calls.filter((c) => c.method === "POST" && c.path.startsWith(`${BASE}/users`));
    expect(posts.map((c) => c.path)).toEqual([`${BASE}/users?dryRun=true`, `${BASE}/users`]);
    expect(posts[0]!.body).toMatchObject({ email: "anne@example.com", name: "Anne Larsen", delivery: "link" });
    expect(posts[1]!.confirmToken).toBe("ct_invite");
    expect(posts[1]!.idempotencyKey).toBeTruthy();
    expect(within(dialog).getByTestId("handed-link").textContent).toMatch(/Single-use link, valid until .*2099/);
    expect(within(dialog).getByTestId("handed-link-trust").textContent).toBe("Anyone who opens it signs in as Anne Larsen. Share it only over a channel you trust.");
    expect(within(dialog).getByRole("textbox", { name: "Invitation link for Anne Larsen" })).toBe(url);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("handed-link-copy"));
    await waitFor(() => expect(within(dialog).getByTestId("handed-link-status").textContent).toBe("Copied"));
    expect(writeText).toHaveBeenCalledWith(link);
    fireEvent.click(within(dialog).getByTestId("invite-done"));
    expect((await screen.findByTestId("document-said")).textContent).toBe("Invitation link created for Anne Larsen.");
    await waitFor(() => expect(screen.queryByTestId("invite-dialog")).toBeNull());
  });

  it("says a host without email can't send it, and turns to the link, with a new key for the next request", async () => {
    const fake = peopleHost((call) => {
      if (call.method !== "POST" || !call.path.startsWith(`${BASE}/users`) || call.path.includes("/users/")) return undefined;
      if ((call.body as { delivery?: string } | null)?.delivery !== "link") return problem(503, "unavailable", "emailUnavailable", "No email sender is configured on this host.", "Use delivery=link.");
      const body = { user: user("anne@example.com", { state: "invited" }), sentTo: null, expiresAt: "2099-12-13T10:00:00Z" };
      return call.path.endsWith("?dryRun=true") ? { status: 200, body: { ...body, link: null }, headers: { "aronia-confirm-token": "ct_invite" } } : { status: 201, body: { ...body, link: "https://cms.example.com/auth/invitation?token=inv_3" } };
    });
    renderAt("/admin/people", fake);
    fireEvent.click(await screen.findByTestId("people-invite"));
    const dialog = await screen.findByTestId("invite-dialog");
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Email" }), { target: { value: "anne@example.com" } });
    fireEvent.click(within(dialog).getByTestId("invite-confirm"));
    const alert = await within(dialog).findByRole("alert");
    expect(alert.textContent).toContain("This host can't send email");
    expect(alert.textContent).toContain("Choose “Get a link to share” instead");
    expect((within(dialog).getByRole("radio", { name: /Get a link to share/ }) as HTMLInputElement).checked).toBe(true);
    expect(within(dialog).getByTestId("invite-confirm").textContent).toBe("Get link");
    expect(await axeViolations()).toEqual([]);
    const first = fake.calls.find((c) => c.method === "POST" && c.path === `${BASE}/users`)!.idempotencyKey;
    fake.calls.length = 0;
    // The next try (the link) is a new request.
    fireEvent.click(within(dialog).getByTestId("invite-confirm"));
    await waitFor(() => expect(fake.calls.some((c) => c.method === "POST" && c.path === `${BASE}/users?dryRun=true`)).toBe(true));
    await waitFor(() => expect(fake.calls.some((c) => c.method === "POST" && c.path === `${BASE}/users`)).toBe(true));
    expect(fake.calls.find((c) => c.method === "POST" && c.path === `${BASE}/users`)!.idempotencyKey).not.toBe(first);
    expect(await within(dialog).findByTestId("handed-link-url")).toBeTruthy();
  });

  it("makes a recovery link for someone active, by email or as a link to share", async () => {
    const recover = (call: Call) => call.method === "POST" && call.path.startsWith(`${BASE}/users/per`) && call.path.includes("/recover");
    const fake = peopleHost((call) => {
      if (!recover(call)) return undefined;
      const byLink = (call.body as { delivery?: string } | null)?.delivery === "link";
      if (call.path.endsWith("?dryRun=true")) return { status: 200, body: { user: PER, sentTo: null, expiresAt: "2099-12-13T10:00:00Z", link: null }, headers: { "aronia-confirm-token": "ct_recover" } };
      return { status: 200, body: { user: PER, sentTo: byLink ? null : "per@example.com", expiresAt: "2099-12-13T10:00:00Z", link: byLink ? "https://cms.example.com/auth/recovery?token=rec_1" : null } };
    });
    renderAt("/admin/people", fake);
    // Not offered for someone invited.
    await openPerson("Kari Nordmann");
    expect(screen.getByTestId("person-resend")).toBeTruthy();
    expect(screen.queryByTestId("person-recover")).toBeNull();
    fireEvent.click(within(screen.getByTestId("breadcrumbs")).getByRole("link", { name: "People" }));

    await openPerson("Per Hansen");
    await act("recover");
    let dialog = await screen.findByTestId("recover-dialog");
    expect(within(dialog).getByRole("heading").textContent).toBe("A recovery link for Per Hansen");
    expect(dialog.textContent).toContain("registers a new passkey");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("recover-confirm"));
    await waitFor(() => expect(fake.calls.find(recover)?.body).toEqual({}));
    expect((await screen.findByTestId("document-said")).textContent).toBe("A recovery link went to per@example.com.");

    fake.calls.length = 0;
    await openPerson("Per Hansen");
    await act("recover");
    dialog = await screen.findByTestId("recover-dialog");
    fireEvent.click(within(dialog).getByTestId("recover-link"));
    const url = (await within(dialog).findByRole("textbox", { name: "Recovery link for Per Hansen" })) as HTMLInputElement;
    expect(url.value).toBe("https://cms.example.com/auth/recovery?token=rec_1");
    const calls = fake.calls.filter(recover);
    expect(calls.map((c) => c.path.endsWith("?dryRun=true"))).toEqual([true, false]);
    expect(calls[1]!.confirmToken).toBe("ct_recover");
    expect(calls[1]!.body).toEqual({ delivery: "link" });
    expect(within(dialog).getByTestId("handed-link-trust").textContent).toContain("signs in as Per Hansen");
    // Without the clipboard: the link is selected to copy by hand.
    Object.defineProperty(navigator, "clipboard", { value: { writeText: () => Promise.reject(new Error("denied")) }, configurable: true });
    fireEvent.click(within(dialog).getByTestId("handed-link-copy"));
    await waitFor(() => expect(within(dialog).getByTestId("handed-link-status").textContent).toContain("the link is selected"));
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("recover-done"));
    await waitFor(() => expect(screen.getByTestId("document-said").textContent).toBe("Recovery link created for Per Hansen."));
  });

  it("sends an invitation again as a link to share instead", async () => {
    const fake = peopleHost((call) => {
      if (call.method !== "POST" || !call.path.startsWith(`${BASE}/users`) || call.path.includes("/users/")) return undefined;
      if (call.path.endsWith("?dryRun=true")) return { status: 200, body: { user: KARI, sentTo: null, expiresAt: "2099-12-13T10:00:00Z", link: null }, headers: { "aronia-confirm-token": "ct_resend" } };
      return { status: 201, body: { user: KARI, sentTo: null, expiresAt: "2099-12-13T10:00:00Z", link: "https://cms.example.com/auth/invitation?token=inv_2" } };
    });
    renderAt("/admin/people", fake);
    await openPerson("Kari Nordmann");
    await act("resend");
    const dialog = await screen.findByTestId("resend-dialog");
    fireEvent.click(within(dialog).getByTestId("resend-link"));
    expect(((await within(dialog).findByTestId("handed-link-url")) as HTMLInputElement).value).toBe("https://cms.example.com/auth/invitation?token=inv_2");
    const posts = fake.calls.filter((c) => c.method === "POST" && c.path.startsWith(`${BASE}/users`));
    expect(posts.map((c) => [c.path, c.body, c.confirmToken])).toEqual([
      [`${BASE}/users?dryRun=true`, { email: "kari@example.com", delivery: "link" }, null],
      [`${BASE}/users`, { email: "kari@example.com", delivery: "link" }, "ct_resend"],
    ]);
    fireEvent.click(within(dialog).getByTestId("resend-done"));
    await waitFor(() => expect(screen.getByTestId("document-said").textContent).toBe("Invitation link created for Kari Nordmann."));
  });

  it("speaks Norwegian", async () => {
    renderAt("/admin/people", peopleHost(undefined, accessOf({ operations: [...(accessOf()["operations"] as string[]), ...PEOPLE_OPS], permissions: ["users.manage"], preferences: { language: "nb" } })));
    expect(await screen.findByRole("heading", { level: 1, name: "Personer" })).toBeTruthy();
    const table = await screen.findByTestId("people-list");
    expect(within(table).getByText("Per Hansen").closest("tr")!.textContent).toContain("2 passnøkler, et passord og Corp SSO");
    expect(within(table).getByText("Kari Nordmann").closest("tr")!.textContent).toContain("Redaktørfra konfigurasjonen");
    expect(await axeViolations()).toEqual([]);
  });
});

describe("confirming it's you", () => {
  /** Where the step-up page the page went to comes back to, checked to be People with a nonce and nothing else. */
  async function sentToStepUp(host: ReturnType<typeof fakeHost>): Promise<string> {
    await waitFor(() => expect(host.navigated.length).toBe(1));
    const target = new URL(host.navigated[0]!, "https://cms.example.com");
    expect(target.pathname).toBe("/auth/step-up");
    const back = target.searchParams.get("return") ?? "";
    expect(back).toMatch(/^\/admin\/people\?resume=[0-9a-f]{32}$/);
    cleanup();
    return back;
  }

  const writes = (host: ReturnType<typeof fakeHost>) => host.calls.filter((c) => c.method !== "GET" && c.path.startsWith(`${BASE}/users`));

  it("comes back to the invitation as it was filled in, sends nothing by itself, and is finished there", async () => {
    const plain = fakeHost(libraryPeople({ needsStepUp: true }));
    renderAt("/admin/people", plain);
    fireEvent.click(await screen.findByTestId("people-invite"));
    let dialog = await screen.findByTestId("invite-dialog");
    expect(within(dialog).getByTestId("people-step-up").textContent).toContain("verify your identity first");
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Email" }), { target: { value: "anne@example.com" } });
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Name (optional)" }), { target: { value: "Anne Larsen" } });
    fireEvent.click(within(dialog).getByRole("button", { name: /Language of the email/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Norwegian Bokmål" }));
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: /Editor/ }));
    fireEvent.click(within(dialog).getByRole("radio", { name: /Get a link to share/ }));
    fireEvent.click(within(dialog).getByTestId("invite-confirm"));
    const back = await sentToStepUp(plain);
    // What is kept is the form alone: no confirm token, no key, no link.
    expect(Object.keys(JSON.parse(sessionStorage.getItem("aronia:people-intent")!) as object).sort()).toEqual(["at", "delivery", "email", "grants", "kind", "language", "name", "nonce", "owner", "roles"]);

    const stepped = fakeHost(libraryPeople());
    const { router } = renderAt(back, stepped);
    dialog = await screen.findByTestId("invite-dialog");
    expect(within(dialog).getByTestId("people-resumed").textContent).toContain("Nothing has been done yet");
    expect((within(dialog).getByRole("textbox", { name: "Email" }) as HTMLInputElement).value).toBe("anne@example.com");
    expect((within(dialog).getByRole("textbox", { name: "Name (optional)" }) as HTMLInputElement).value).toBe("Anne Larsen");
    expect(within(dialog).getByRole("button", { name: /Their language/ }).textContent).toContain("Norwegian Bokmål");
    expect(((await within(dialog).findByRole("checkbox", { name: /Editor/ })) as HTMLInputElement).checked).toBe(true);
    expect((within(dialog).getByRole("radio", { name: /Get a link to share/ }) as HTMLInputElement).checked).toBe(true);
    expect(sessionStorage.getItem("aronia:people-intent")).toBeNull();
    expect(router.state.location.search).toEqual({});
    expect(await axeViolations()).toEqual([]);
    expect(writes(stepped)).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("invite-confirm"));
    expect(await within(dialog).findByTestId("handed-link-url")).toBeTruthy();
    expect(writes(stepped).map((c) => c.body)).toEqual(Array(2).fill({ email: "anne@example.com", name: "Anne Larsen", roles: ["editor"], language: "nb", delivery: "link" }));
    // The next invitation starts empty.
    fireEvent.click(within(dialog).getByTestId("invite-done"));
    fireEvent.click(await screen.findByTestId("people-invite"));
    dialog = await screen.findByTestId("invite-dialog");
    expect((within(dialog).getByRole("textbox", { name: "Email" }) as HTMLInputElement).value).toBe("");
    expect(within(dialog).queryByTestId("people-resumed")).toBeNull();
  });

  it("comes back to the roles as chosen, not to the ones stored", async () => {
    const plain = fakeHost(libraryPeople({ needsStepUp: true }));
    renderAt("/admin/people", plain);
    await openPerson("Nora Berg");
    await act("roles");
    let dialog = await screen.findByTestId("roles-dialog");
    const reviewer = (await within(dialog).findByRole("checkbox", { name: /Reviewer/i })) as HTMLInputElement;
    const before = reviewer.checked;
    fireEvent.click(reviewer);
    fireEvent.click(within(dialog).getByTestId("roles-save"));
    const back = await sentToStepUp(plain);
    const sent = writes(plain).at(-1)!.body;

    const stepped = fakeHost(libraryPeople());
    renderAt(back, stepped);
    dialog = await screen.findByTestId("roles-dialog");
    expect(within(dialog).getByTestId("people-resumed")).toBeTruthy();
    await waitFor(() => expect((within(dialog).getByRole("checkbox", { name: /Reviewer/i }) as HTMLInputElement).checked).toBe(!before));
    expect(writes(stepped)).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("roles-save"));
    await waitFor(() => expect(writes(stepped).map((c) => c.body)).toEqual([sent]));
  });

  it("reads the person again for a deletion, a recovery link and enabling, and waits for the person each time", async () => {
    const rows = [
      { name: "Nora Berg", item: "delete", dialog: "delete-dialog", confirm: "delete-confirm", path: "/delete" },
      { name: "Nora Berg", item: "recover", dialog: "recover-dialog", confirm: "recover-confirm", path: "/recover" },
      { name: "Per Hansen", item: "enable", dialog: "enable-dialog", confirm: "enable-confirm", path: "/enable" },
    ];
    for (const row of rows) {
      const plain = fakeHost(libraryPeople({ needsStepUp: true }));
      renderAt("/admin/people", plain);
      await openPerson(row.name);
      await act(row.item);
      let dialog = await screen.findByTestId(row.dialog);
      // The person reads what it does first: opening the dialog never leaves the page, though the dry run was refused.
      await waitFor(() => expect((within(dialog).getByTestId(row.confirm) as HTMLButtonElement).disabled).toBe(false));
      expect(plain.navigated).toEqual([]);
      expect(within(dialog).queryByRole("alert")).toBeNull();
      fireEvent.click(within(dialog).getByTestId(row.confirm));
      const back = await sentToStepUp(plain);

      const stepped = fakeHost(libraryPeople());
      renderAt(back, stepped);
      dialog = await screen.findByTestId(row.dialog);
      expect(within(dialog).getByTestId("people-resumed")).toBeTruthy();
      await waitFor(() => expect((within(dialog).getByTestId(row.confirm) as HTMLButtonElement).disabled).toBe(false));
      expect(writes(stepped).filter((c) => !c.path.includes("dryRun=true"))).toEqual([]);
      fireEvent.click(within(dialog).getByTestId(row.confirm));
      await waitFor(() => expect(writes(stepped).filter((c) => !c.path.includes("dryRun=true")).map((c) => c.path.slice(-row.path.length))).toEqual([row.path]));
      cleanup();
    }
  });

  it("fills in nothing for somebody else who signed in on the tab, and keeps it for nobody", async () => {
    const forms = [
      { kind: "invite", email: "anne@example.com", name: "Anne Larsen", roles: ["editor"], grants: [], language: "nb", delivery: "link" },
      { kind: "delete", user: "nora@example.com" },
    ] as const;
    for (const form of forms) {
      const nonce = keepPeopleIntent(OLA, form.kind === "invite" ? { ...form, roles: [...form.roles], grants: [] } : form);
      const host = fakeHost(libraryPeople(), { user: { id: "kari@example.com", name: "Kari Nordmann", email: "kari@example.com" } });
      const { router } = renderAt(`/admin/people?resume=${nonce}`, host);
      await screen.findByTestId("people-list");
      await waitFor(() => expect(router.state.location.search).toEqual({}));
      expect(sessionStorage.getItem("aronia:people-intent")).toBeNull();
      await new Promise((r) => setTimeout(r, 50));
      expect(screen.queryByRole("dialog")).toBeNull();
      expect(screen.queryByRole("alertdialog")).toBeNull();
      expect(writes(host)).toEqual([]);
      cleanup();
    }
  });

  it("waits for a session that loads late, then fills the form in for its own person", async () => {
    const nonce = keepPeopleIntent(OLA, { kind: "invite", email: "anne@example.com", name: "", roles: [], grants: [], language: "nb", delivery: "email" });
    let signIn = () => {};
    renderAt(`/admin/people?resume=${nonce}`, fakeHost(libraryPeople(), { signedIn: new Promise<void>((resolve) => (signIn = resolve)) }));
    await new Promise((r) => setTimeout(r, 50));
    expect(sessionStorage.getItem("aronia:people-intent")).not.toBeNull();
    signIn();
    const dialog = await screen.findByTestId("invite-dialog");
    expect((within(dialog).getByRole("textbox", { name: "Email" }) as HTMLInputElement).value).toBe("anne@example.com");
  });

  it("opens nothing for a nonce this tab never made, a used one or an old one", async () => {
    const intent = { kind: "delete", user: "nora@example.com" } as const;
    renderAt("/admin/people?resume=0123456789abcdef0123456789abcdef", fakeHost(libraryPeople()));
    await screen.findByTestId("people-list");
    expect((await screen.findByTestId("toast")).textContent).toContain("Nothing was done. Start again.");
    expect(screen.queryByRole("alertdialog")).toBeNull();
    const nonce = keepPeopleIntent(OLA, intent, 1_000);
    expect(takePeopleIntent(OLA, nonce, 1_000 + 16 * 60_000)).toBeNull();
    const fresh = keepPeopleIntent(OLA, intent, 1_000);
    expect(takePeopleIntent(OLA, fresh, 2_000)).toEqual(intent);
    expect(takePeopleIntent(OLA, fresh, 2_000)).toBeNull();
  });
});
