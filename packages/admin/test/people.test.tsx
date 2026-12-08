import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, problem, renderAt, type Call, type Json } from "./harness.js";

afterEach(cleanup);

const BASE = "/api/authoring/v1";
const PEOPLE_OPS = ["users.list", "users.invite", "users.setRoles", "users.disable", "users.enable", "users.delete", "users.revokeInvitation", "roles.list"];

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
    if (url.pathname === `${BASE}/users` && call.method === "GET") {
      if (url.searchParams.get("after") === "per@example.com") return { status: 200, body: { items: [user("zoe@example.com", { name: "Zoe" })], next: null } };
      return { status: 200, body: { items: [KARI, PER], next: "per@example.com" } };
    }
    return undefined;
  });
}

async function openActions(name: string) {
  const row = (await screen.findByText(name)).closest("tr")!;
  fireEvent.click(within(row as HTMLElement).getByRole("button", { name: `Actions for ${name}` }));
  return screen.findByRole("menu");
}

describe("what disabling ends", () => {
  it("names only the counts that aren't zero", async () => {
    const { revokesText } = await import("../src/pages/People.js");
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
      title: "Someone must be able to give people roles",
      message: "This person is the last one who can give people roles, and must keep that ability.",
      hint: "First give someone else who has signed in a role that manages roles.",
      reason: "lastRoleManager",
    });
    expect(describeProblem(refusal, createI18n("nb"))).toMatchObject({
      title: "Noen må kunne gi andre roller",
      message: "Denne personen er den siste som kan gi andre roller, og må derfor beholde den muligheten.",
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
    expect(kari.textContent).toContain("Nothing yet");
    expect(kari.textContent).toMatch(/Invitation open until/);
    const per = within(table).getByText("Per Hansen").closest("tr")!;
    expect(per.textContent).toContain("Administrator");
    // Providers by the names the core gives them (a configured display name).
    expect(per.textContent).toContain("Viewerfrom Corp SSO");
    expect(per.textContent).toContain("2 passkeys, a password, and Corp SSO");
    expect(screen.getByTestId("people-count").textContent).toBe("The first 2 people");
    expect(await axeViolations()).toEqual([]);

    fireEvent.click(screen.getByRole("button", { name: "Show more" }));
    expect(await within(table).findByText("Zoe")).toBeTruthy();
    expect(screen.getByTestId("people-count").textContent).toBe("3 people");

    fireEvent.change(screen.getByRole("searchbox", { name: "Search people" }), { target: { value: "nordmann" } });
    await waitFor(() => expect(fake.calls.some((c) => c.method === "GET" && c.path.includes("q=nordmann"))).toBe(true));

    fireEvent.click(screen.getByRole("button", { name: /State/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Disabled" }));
    await waitFor(() => expect(fake.calls.some((c) => c.method === "GET" && c.path.includes("state=disabled") && c.path.includes("q=nordmann"))).toBe(true));
  });

  it("is in the navigation only for people who manage users (users.list needs it)", async () => {
    renderAt("/admin/", peopleHost(undefined, accessOf({ permissions: ["content.read", "content.write"] })));
    const nav = await screen.findByRole("navigation", { name: "Sections" });
    await waitFor(() => expect(within(nav).getAllByRole("link").map((a) => a.textContent)).toEqual(["Home", "Content", "Assets", "Changesets", "Settings"]));
    cleanup();
    // roles.manage alone: users.list would refuse, so no section (roles are set through the API and CLI).
    renderAt("/admin/", peopleHost(undefined, accessOf({ permissions: ["content.read", "roles.manage"] })));
    const nav2 = await screen.findByRole("navigation", { name: "Sections" });
    await waitFor(() => expect(within(nav2).getAllByRole("link").map((a) => a.textContent)).toEqual(["Home", "Content", "Assets", "Changesets", "Settings"]));
    cleanup();
    renderAt("/admin/", peopleHost(undefined, accessOf({ permissions: ["content.read", "users.manage"] })));
    const nav3 = await screen.findByRole("navigation", { name: "Sections" });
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
    expect((await screen.findByTestId("people-done")).textContent).toBe("Invitation sent to anne@example.com in Norwegian Bokmål.");
    expect(screen.getByTestId("people-status").textContent).toContain("Invitation sent");
  });

  it("sets roles with configuration and provider roles read-only, and shows the core's refusal", async () => {
    let refuse = true;
    const fake = peopleHost((call) => {
      if (call.method !== "PUT") return undefined;
      if (refuse) return problem(403, "forbidden", "ownUser", "You can't take roles.manage away from yourself: nobody might be left to give it back.", "Ask another administrator.");
      return { status: 200, body: PER };
    });
    renderAt("/admin/people", fake);
    const menu = await openActions("Per Hansen");
    fireEvent.click(within(menu).getByRole("menuitem", { name: "Set roles…" }));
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
    await waitFor(() => expect(fake.calls.find((c) => c.method === "PUT")?.body).toEqual({ roles: ["editor"] }));
    // The admin's own words for the refusal, not the core's (which name the permission).
    expect(await within(dialog).findByText(/It would take away your own access, or your own way to give people roles/)).toBeTruthy();
    expect(within(dialog).queryByText(/roles\.manage/)).toBeNull();
    refuse = false;
    fireEvent.click(within(dialog).getByTestId("roles-save"));
    expect((await screen.findByTestId("people-done")).textContent).toBe("Roles saved for Per Hansen.");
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
    const menu = await openActions("Per Hansen");
    fireEvent.click(within(menu).getByRole("menuitem", { name: "Disable…" }));
    const dialog = await screen.findByTestId("disable-dialog");
    expect((await within(dialog).findByTestId("disable-revokes")).textContent).toBe("This ends 2 sessions, revokes 3 tokens, and ends 1 app connection.");
    expect(dialog.getAttribute("role")).toBe("alertdialog");
    fireEvent.click(within(dialog).getByTestId("disable-confirm"));
    await waitFor(() => expect(fake.calls.find((c) => c.method === "POST" && c.path.endsWith("/disable"))?.confirmToken).toBe("ct_disable"));
    expect((await screen.findByTestId("people-done")).textContent).toBe("Per Hansen is disabled.");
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
    let menu = await openActions("Kari Nordmann");
    fireEvent.click(within(menu).getByRole("menuitem", { name: "Send the invitation again…" }));
    fireEvent.click(within(await screen.findByTestId("resend-dialog")).getByTestId("resend-confirm"));
    await waitFor(() => expect(fake.calls.find((c) => c.method === "POST" && c.path === `${BASE}/users`)?.body).toEqual({ email: "kari@example.com" }));
    expect((await screen.findByTestId("people-done")).textContent).toBe("A new invitation went to kari@example.com.");

    menu = await openActions("Kari Nordmann");
    fireEvent.click(within(menu).getByRole("menuitem", { name: "Revoke the invitation…" }));
    fireEvent.click(within(await screen.findByTestId("revoke-dialog")).getByTestId("revoke-confirm"));
    await waitFor(() => expect(screen.getByTestId("people-done").textContent).toBe("The invitation to Kari Nordmann is revoked."));

    menu = await openActions("Kari Nordmann");
    fireEvent.click(within(menu).getByRole("menuitem", { name: "Delete…" }));
    const dialog = await screen.findByTestId("delete-dialog");
    await waitFor(() => expect((within(dialog).getByTestId("delete-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("delete-confirm"));
    await waitFor(() => expect(fake.calls.find((c) => c.method === "POST" && c.path.endsWith("/delete"))?.confirmToken).toBe("ct_delete"));
    await waitFor(() => expect(screen.getByTestId("people-done").textContent).toBe("Kari Nordmann is deleted."));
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
