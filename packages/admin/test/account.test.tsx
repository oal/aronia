import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { fakeHost, renderAt, type Json } from "./harness.js";

afterEach(cleanup);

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
    expect(screen.getByText(/recovery link by email/)).toBeTruthy();
    expect(fake.calls.some((c) => c.path.endsWith("/delete"))).toBe(false);
    fireEvent.click(screen.getByRole("button", { name: "Remove it anyway" }));
    await waitFor(() => expect(fake.calls.find((c) => c.path.endsWith("/delete"))?.body).toEqual({ allowLastSignInMethod: true }));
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
