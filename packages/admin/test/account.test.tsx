import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { INTENT_LIFETIME_MS, keepIntent } from "../src/model/intents.js";
import { planHash, schemaHost } from "../testing/fixtures.js";
import { accessOf, axeViolations, fakeHost, problem, renderAt, sizeWindow, type Json } from "./harness.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

describe("the passkeys page", () => {
  function host(signIn: { passkeys: number; password: boolean; providers: string[] }) {
    const items: Json[] = [{ id: "q83vEjRWeJA", name: "Laptop", createdAt: "2026-11-01T10:00:00Z", lastUsedAt: null, backedUp: true, transports: [] }];
    return fakeHost((call) => {
      if (call.path === "/api/authoring/v1/passkeys") return { status: 200, body: { items, signIn } };
      if (call.path === "/api/authoring/v1/passkeys/q83vEjRWeJA/delete") return { status: 200, body: { items: [], signIn: { ...signIn, passkeys: 0 } } };
      return undefined;
    });
  }

  it("explains what removing the last way to sign in means before it sends allowLastSignInMethod", async () => {
    const fake = host({ passkeys: 1, password: false, providers: [] });
    renderAt("/admin/settings/passkeys", fake);
    fireEvent.click(await screen.findByRole("button", { name: "Remove Laptop" }));
    expect(screen.getByText("This is your last way to sign in")).toBeTruthy();
    expect(screen.getByText(/recovery link: by email where this host sends it, or from an administrator/)).toBeTruthy();
    expect(screen.getByText(/Add another passkey first if you can/)).toBeTruthy();
    expect(screen.queryByText(/users\.recover/)).toBeNull();
    expect(screen.queryByText(/invitation/)).toBeNull();
    expect(fake.calls.some((c) => c.path.endsWith("/delete"))).toBe(false);
    fireEvent.click(screen.getByRole("button", { name: "Remove it anyway" }));
    await waitFor(() => expect(fake.calls.find((c) => c.path.endsWith("/delete"))?.body).toEqual({ allowLastSignInMethod: true }));
  });

  it("explains the last way to sign in in Norwegian too, without suggesting an invitation", async () => {
    const fake = host({ passkeys: 1, password: false, providers: [] });
    renderAt("/admin/settings/passkeys", fake, { browserLanguages: ["nb-NO"] });
    fireEvent.click(await screen.findByRole("button", { name: "Fjern Laptop" }));
    expect(screen.getByText("Dette er din siste måte å logge inn på")).toBeTruthy();
    expect(screen.getByText(/gjenopprettingslenke: på e-post der denne tjenesten sender det, eller fra en administrator/)).toBeTruthy();
    expect(screen.queryByText(/users\.recover/)).toBeNull();
    expect(screen.queryByText(/invitasjon/)).toBeNull();
  });

  it("says who is signed out, and goes to the sign-in page when this session began with the passkey", async () => {
    const signIn = { passkeys: 2, password: false, providers: [] };
    const passkey = (id: string, name: string, more: { [key: string]: Json } = {}): Json => ({ id, name, createdAt: "2026-11-01T10:00:00Z", lastUsedAt: null, backedUp: true, transports: [], ...more });
    const fake = fakeHost((call) => {
      if (call.path === "/api/authoring/v1/passkeys") return { status: 200, body: { items: [passkey("a", "Laptop", { current: true }), passkey("b", "Phone")], signIn } };
      if (call.path === "/api/authoring/v1/passkeys/a/delete") return { status: 200, body: { items: [], signIn, signedOut: true } };
      if (call.path === "/api/authoring/v1/passkeys/b/delete") return { status: 200, body: { items: [], signIn } };
      return undefined;
    });
    renderAt("/admin/settings/passkeys", fake);
    fireEvent.click(await screen.findByRole("button", { name: "Remove Phone" }));
    let dialog = await screen.findByRole("alertdialog");
    expect(within(dialog).getByText(/You stay signed in here/)).toBeTruthy();
    fireEvent.click(within(dialog).getByRole("button", { name: "Remove" }));
    await screen.findByText("Removed.");
    expect(fake.navigated).toEqual([]);
    fireEvent.click(await screen.findByRole("button", { name: "Remove Laptop" }));
    dialog = await screen.findByRole("alertdialog");
    expect(within(dialog).getByText(/you are signed out here too/)).toBeTruthy();
    fireEvent.click(within(dialog).getByRole("button", { name: "Remove" }));
    await waitFor(() => expect(fake.navigated).toEqual(["/auth/signin?return=%2Fadmin%2Fsettings%2Fpasskeys"]));
  });
});

describe("the connections page", () => {
  it("lists your connections with their kind and host, and revokes one", async () => {
    let revoked = false;
    const fake = fakeHost((call) => {
      if (call.path.startsWith("/api/authoring/v1/connections?") || call.path === "/api/authoring/v1/connections") {
        return {
          status: 200,
          body: {
            items: revoked
              ? []
              : [
                  {
                    id: "c1",
                    user: "ola@example.com",
                    clientId: "https://claude.example.com/client.json",
                    client: "Claude",
                    kind: "metadata",
                    scopes: ["content:read", "content:write"],
                    audience: "mcp",
                    createdAt: "2026-11-01T10:00:00Z",
                    expiresAt: "2026-12-01T10:00:00Z",
                    revokedAt: null,
                    lastUsedAt: "2026-11-29T09:00:00Z",
                  },
                ],
            next: null,
          },
        };
      }
      if (call.path === "/api/authoring/v1/connections/c1/revoke") {
        revoked = true;
        return { status: 200, body: { id: "c1" } };
      }
      return undefined;
    });
    renderAt("/admin/settings/connections", fake);
    expect(await screen.findByText("claude.example.com")).toBeTruthy();
    expect(screen.getByText("App (metadata document)")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Revoke Claude" }));
    // A dialog asks first; nothing is revoked until it is confirmed.
    const dialog = await screen.findByRole("alertdialog");
    expect(within(dialog).getByText("Revoke Claude?")).toBeTruthy();
    expect(revoked).toBe(false);
    fireEvent.click(within(dialog).getByRole("button", { name: "Revoke" }));
    expect(await screen.findByText("No live connections.")).toBeTruthy();
  });
});

describe("the sites page", () => {
  it("shows each site's locales, addresses, origin, aliases and indexing, read only, and warns about a missing origin", async () => {
    const fake = fakeHost((call) =>
      call.path === "/api/authoring/v1/sites"
        ? {
            status: 200,
            body: {
              items: [
                { id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://www.example.com", aliases: ["example.com", "www.example.org:8443"], indexable: true },
                { id: "docs", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: null, aliases: [], indexable: false },
              ],
            },
          }
        : undefined,
    );
    renderAt("/admin/system/sites", fake);
    const main = (await screen.findByRole("heading", { name: "www.example.com" })).closest("section")!;
    expect(within(main).getByText("https://www.example.com")).toBeTruthy();
    expect(within(main).getByText("example.com, www.example.org:8443")).toBeTruthy();
    expect(within(main).getByText("May index")).toBeTruthy();
    expect(within(main).getByText(/Every address but the default locale's/)).toBeTruthy();
    expect(within(main).getByText("Configured under Aronia:Sites:main.")).toBeTruthy();
    const docs = screen.getByRole("heading", { name: "docs" }).closest("section")!;
    expect(within(docs).getByText("Not configured")).toBeTruthy();
    expect(within(docs).getByText("Asked not to index")).toBeTruthy();
    expect(within(docs).getByText(/Set Aronia:Sites:docs:Origin\./)).toBeTruthy();
    expect(screen.getByText(/come from this environment's host configuration/)).toBeTruthy();
    // Nothing on the page writes.
    expect(screen.queryAllByRole("textbox")).toHaveLength(0);
    expect(fake.calls.filter((c) => c.method !== "GET" && c.path.startsWith("/api/")).map((c) => c.path)).toEqual([]);
  });

  it("shows each locale's own origin and aliases on a site with a host per locale, and warns about a locale without one", async () => {
    const fake = fakeHost((call) =>
      call.path === "/api/authoring/v1/sites"
        ? {
            status: 200,
            body: {
              items: [
                {
                  id: "hosts", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "hostPerLocale", origin: "https://www.example.com", aliases: [], indexable: true,
                  origins: { en: "https://www.example.com" }, localeAliases: { en: [], nb: ["example.no"] },
                },
              ],
            },
          }
        : undefined,
    );
    renderAt("/admin/system/sites", fake);
    const site = (await screen.findByRole("heading", { name: "www.example.com" })).closest("section")!;
    expect(within(site).getByText(/Each locale on its own host/)).toBeTruthy();
    expect(within(site).getByText("Origin (en)")).toBeTruthy();
    expect(within(site).getByText("https://www.example.com")).toBeTruthy();
    expect(within(site).getByText("Aliases (nb)")).toBeTruthy();
    expect(within(site).getByText("example.no")).toBeTruthy();
    expect(within(site).getByText(/nb has no origin here.*Aronia:Sites:hosts:Locales:nb:Origin\./)).toBeTruthy();
    expect(within(site).queryByText("Origin")).toBeNull();
  });
});

describe("the connections page", () => {
  const open = (providerRoles: Json) => {
    const fake = fakeHost((call) => (call.path === "/api/authoring/v1/access" ? { status: 200, body: accessOf({ providerRoles }) } : undefined));
    renderAt("/admin/settings/connections", fake);
  };
  const from = { provider: "Example SSO", roles: ["editor"], confirmedAt: "2026-09-01T08:00:00Z", countsUntil: "2026-09-08T08:00:00Z" };

  it("says until when roles from an identity provider count for them", async () => {
    open([{ ...from, lapsed: false }]);
    expect((await screen.findByTestId("provider-roles")).textContent).toMatch(/Your roles from Example SSO count .* until .*2026/);
    expect(screen.queryByTestId("provider-roles-lapsed")).toBeNull();
  });

  it("says to sign in through the provider again when they don't count any more", async () => {
    open([{ ...from, lapsed: true }]);
    const notice = await screen.findByTestId("provider-roles-lapsed");
    expect(notice.textContent).toContain("Sign in through Example SSO again");
    expect(notice.textContent).toContain("they work again at once");
  });

  it("says that a provider is gone instead of naming its sign-in", async () => {
    open([{ ...from, lapsed: true, removed: true }]);
    const notice = await screen.findByTestId("provider-roles-removed");
    expect(notice.textContent).toContain("doesn't give those roles here any more");
    expect(notice.textContent).not.toContain("Sign out");
  });
});

describe("roles that don't count in this session", () => {
  const openWith = (answer: { status: number; body: Json }) => {
    const fake = fakeHost((call) => (call.path === "/api/authoring/v1/access" ? answer : undefined));
    renderAt("/admin/settings/connections", fake);
    return fake;
  };

  it("are named above every page, with the way to have them again, and once only", async () => {
    const providerRoles: Json = [{ provider: "Example SSO", roles: ["editor"], confirmedAt: "2026-09-01T08:00:00Z", countsUntil: "2026-09-08T08:00:00Z", lapsed: true }];
    const fake = openWith({ status: 200, body: accessOf({ providerRoles, signInAgain: [{ provider: "Example SSO" }] }) });
    const notice = await screen.findByTestId("roles-not-counting");
    expect(notice.textContent).toContain("Sign in through Example SSO again");
    // Not in the bar, which stays while the page scrolls: in a small window the notice would cover the page.
    const stage = document.querySelector(".stage")!;
    expect(notice.closest(".bar")).toBeNull();
    expect([...stage.children].map((c) => c.className)).toEqual(["roles-notice", "app-main", "stage-notes"]);
    expect(stage.children[0]!.contains(notice)).toBe(true);
    expect(screen.queryByTestId("provider-roles-lapsed")).toBeNull();
    fireEvent.click(within(notice).getByRole("button", { name: "Sign out to sign in again" }));
    await waitFor(() => expect(fake.calls.some((c) => c.path === "/auth/signout")).toBe(true));
  });

  it("are named also when nothing else lets the person in", async () => {
    openWith({ status: 403, body: { code: "refused", reason: "providerSignInRequired", title: "The operation was refused", status: 403, provider: "Example SSO" } });
    expect((await screen.findByTestId("roles-not-counting", {}, { timeout: 4000 })).textContent).toContain("Sign in through Example SSO again");
  });

  it("are named over an address with nothing to show", async () => {
    const fake = fakeHost((call) => (call.path === "/api/authoring/v1/access" ? { status: 200, body: accessOf({ operations: ["changesets.get"], signInAgain: [{ provider: "Example SSO" }] }) } : undefined));
    renderAt("/admin/preview?site=main&layer=shared&path=/", fake, { previewUrl: "https://www.example.com/__aronia/preview?path=/#token={token}" });
    const notice = await screen.findByTestId("roles-not-counting");
    expect(await screen.findByTestId("address-nothing")).toBeTruthy();
    expect(notice.textContent).toContain("Example SSO");
  });

  it("offer no sign-in at a provider that is gone", async () => {
    openWith({ status: 200, body: accessOf({ signInAgain: [{ provider: "old", removed: true }] }) });
    const notice = await screen.findByTestId("roles-not-counting");
    expect(notice.textContent).toContain("old doesn't give those roles here any more");
    expect(within(notice).queryByRole("button")).toBeNull();
  });
});

/** Where the page went to confirm it's them, and the address it comes back to: `path` with a nonce and nothing else. */
async function sentToStepUp(host: ReturnType<typeof fakeHost>, path: string): Promise<string> {
  await waitFor(() => expect(host.navigated.length).toBe(1));
  const target = new URL(host.navigated[0]!, "https://cms.example.com");
  expect(target.pathname).toBe("/auth/step-up");
  const back = target.searchParams.get("return") ?? "";
  expect(back.replace(/[0-9a-f]{32}$/, "")).toBe(`${path}?resume=`);
  cleanup();
  return back;
}

const stepUpRequired = (path: string) => problem(403, "refused", "stepUpRequired", "This needs a fresh sign-in.", "Confirm it's you.", { stepUp: `/auth/step-up?return=${encodeURIComponent(path)}` });

describe("back from confirming it's you", () => {
  const PASSKEYS = "/admin/settings/passkeys";
  function passkeys(count: number, needsStepUp: boolean) {
    const items: Json[] = ["Laptop", "Phone"].slice(0, count).map((name, i) => ({ id: `k${i}`, name, createdAt: "2026-11-01T10:00:00Z", lastUsedAt: null, backedUp: true, transports: [] }));
    const signIn = { passkeys: count, password: false, providers: [] };
    return fakeHost((call) => {
      if (call.path === "/api/authoring/v1/passkeys") return { status: 200, body: { items, signIn } };
      if (call.method === "POST" && call.path.startsWith("/api/authoring/v1/passkeys/")) return needsStepUp ? stepUpRequired(PASSKEYS) : { status: 200, body: { items: [], signIn } };
      return undefined;
    });
  }
  const removals = (host: ReturnType<typeof fakeHost>) => host.calls.filter((c) => c.path.endsWith("/delete"));

  it("asks again about the passkey that was being removed, and removes it on a press", async () => {
    const plain = passkeys(2, true);
    renderAt(PASSKEYS, plain);
    fireEvent.click(await screen.findByRole("button", { name: "Remove Phone" }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove" }));
    const back = await sentToStepUp(plain, PASSKEYS);

    const stepped = passkeys(2, false);
    const { router } = renderAt(back, stepped);
    const dialog = await screen.findByRole("alertdialog");
    expect(dialog.textContent).toContain("Phone");
    expect(within(dialog).getByTestId("passkeys-resumed").textContent).toContain("Nothing has been done yet");
    expect(dialog.contains(document.activeElement)).toBe(true);
    expect(router.state.location.search).toEqual({});
    expect(sessionStorage.getItem("aronia:passkeys-intent")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    expect(removals(stepped)).toEqual([]);
    fireEvent.click(within(dialog).getByRole("button", { name: "Remove" }));
    await waitFor(() => expect(removals(stepped).map((c) => c.path)).toEqual(["/api/authoring/v1/passkeys/k1/delete"]));
  });

  it("asks again about the last way to sign in, with the focus on keeping it", async () => {
    const plain = passkeys(1, true);
    renderAt(PASSKEYS, plain);
    fireEvent.click(await screen.findByRole("button", { name: "Remove Laptop" }));
    fireEvent.click(screen.getByRole("button", { name: "Remove it anyway" }));
    const back = await sentToStepUp(plain, PASSKEYS);

    const stepped = passkeys(1, false);
    renderAt(back, stepped);
    expect(await screen.findByText("This is your last way to sign in")).toBeTruthy();
    expect(screen.getByTestId("passkeys-resumed")).toBeTruthy();
    await waitFor(() => expect(document.activeElement?.textContent).toBe("Keep it"));
    expect(removals(stepped)).toEqual([]);
  });

  it("opens nothing for an address with a nonce this tab didn't keep", async () => {
    renderAt(`${PASSKEYS}?resume=${"0".repeat(32)}`, passkeys(2, false));
    await screen.findByRole("button", { name: "Remove Phone" });
    expect((await screen.findByTestId("toast")).textContent).toContain("Nothing was done. Start again.");
    expect(screen.queryByRole("alertdialog")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  /** The plan's page, whose approval counts from when it is given. */
  function planned(needsStepUp: boolean) {
    let approved = false;
    return fakeHost((call) => {
      if (call.path === "/api/authoring/v1/schema/plan/approve") {
        if (needsStepUp) return stepUpRequired(PLAN);
        approved = true;
      }
      return schemaHost({ approved })(call);
    });
  }
  const PLAN = `/admin/schema/plans/${planHash}`;
  const approvals = (host: ReturnType<typeof fakeHost>) => host.calls.filter((c) => c.path.endsWith("/schema/plan/approve"));

  it("approves the plan that was being approved, once, and then has no more to approve", async () => {
    const plain = planned(true);
    renderAt(PLAN, plain);
    fireEvent.click(await screen.findByRole("button", { name: "Approve this plan" }));
    const back = await sentToStepUp(plain, PLAN);

    const stepped = planned(false);
    renderAt(back, stepped);
    await screen.findByText("This plan is approved. The changes happen when it is applied.");
    await waitFor(() => expect(screen.queryByRole("button", { name: "Approve this plan" })).toBeNull());
    expect(approvals(stepped).map((c) => c.body)).toEqual([{ planHash }]);
    expect(await axeViolations()).toEqual([]);
  });

  it("says that nothing was done when it was too long ago, or somebody else's (nb)", async () => {
    for (const [owner, at] of [["ola@example.com", Date.now() - INTENT_LIFETIME_MS - 1000], ["kari@example.com", Date.now()]] as const) {
      const { nonce } = keepIntent("plan", owner, { hash: planHash }, at);
      const host = planned(false);
      renderAt(`${PLAN}?resume=${nonce}`, host, { browserLanguages: ["nb-NO"] });
      expect((await screen.findByTestId("toast")).textContent).toContain("Ingenting ble gjort. Start på nytt.");
      expect(approvals(host)).toEqual([]);
      cleanup();
    }
  });

  it("doesn't approve another plan than the one that was asked about", async () => {
    const plain = planned(true);
    renderAt(PLAN, plain);
    fireEvent.click(await screen.findByRole("button", { name: "Approve this plan" }));
    const back = await sentToStepUp(plain, PLAN);
    const stepped = planned(false);
    renderAt(back.replace(planHash, "another"), stepped);
    await waitFor(() => expect(stepped.calls.some((c) => c.path.endsWith("/schema/plan"))).toBe(true));
    expect((await screen.findByTestId("toast")).textContent).toContain("Nothing was done. Start again.");
    expect(approvals(stepped)).toEqual([]);
  });
});
