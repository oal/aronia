// The admin demonstration (`pnpm --filter @aronia-cms/admin build:demo`, into artifacts/admin-demo): the real admin, its
// router and pages, on the fake host the stories use (testing/fakeHost.tsx), answered by demo/host.ts from content kept
// in memory. It opens on the entry editor with "A weekend in Bergen" in the changeset "Spring issue"; the changeset
// Claude asked Ingrid to review is a click away (the admin's own Changesets, or the demo's switch). The preview pane
// frames demo/public/preview, which asks this page for the draft it shows over a BroadcastChannel (demo/preview.ts).
// Everything here is demonstration content. The app never imports demo/.
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createMemoryHistory, RouterProvider } from "@tanstack/react-router";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { AppProvider, AppRoot } from "../src/app.js";
import { createAdminRouter } from "../src/router.js";
import { fakeHost, servicesFor, type FakeHost } from "../testing/fakeHost.js";
import { ids, ingrid } from "./content.js";
import { DemoSwitch, editorPath } from "./DemoSwitch.js";
import { demoHost } from "./host.js";
import { servePreview } from "./preview.js";
import "../src/styles.css";
import "./demo.css";

// Every load starts the same: working in Spring issue, on the journal, without translation mode.
try {
  sessionStorage.setItem("aronia:working-in", ids.springIssue);
  sessionStorage.removeItem("aronia:site");
  sessionStorage.removeItem("aronia:translation");
} catch {
  // Without storage the editor follows the address's changeset.
}

const { handler, store } = demoHost();
const host = fakeHost(handler);

/**
 * The session as the host's token endpoint would answer it for Ingrid, stepped up for the next hour (the fake host's
 * own answers are Ola's, never stepped up). The clock is the real one, so relative times read as now.
 */
const sessionFetch: typeof fetch = async (input, init) => {
  const url = new URL(String(input), window.location.href);
  if (url.pathname === "/auth/session/token") {
    const at = new Date().toISOString();
    const until = new Date(Date.now() + 3_600_000).toISOString();
    const body = {
      access_token: "aro_demo",
      expires_in: 3600,
      csrf: "csrf-demo",
      user: { id: ingrid.id, name: ingrid.name, email: ingrid.id },
      session: { method: "passkey", authenticatedAt: at, steppedUpAt: at, stepUpUntil: until },
    };
    return new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });
  }
  return host.fetch(input, init);
};
const demo: FakeHost = { ...host, fetch: sessionFetch, env: { ...host.env, fetch: sessionFetch, now: () => Date.now() } };

// Each load of the demo has its own store, so its preview pages talk on a channel of their own (a second tab is another demo).
const channelId = crypto.randomUUID();
const previewUrl = new URL(`preview/index.html#channel=${channelId}&token={token}`, window.location.href).toString();
const services = servicesFor(demo, { previewUrl, languages: ["en"], browserLanguages: ["en"] });
const queries = new QueryClient({ defaultOptions: { queries: { staleTime: 0, retry: false, refetchOnWindowFocus: false } } });
const router = createAdminRouter(createMemoryHistory({ initialEntries: [`/admin${editorPath}`] }));

servePreview(store, channelId);

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <AppProvider services={services}>
      <QueryClientProvider client={queries}>
        <AppRoot>
          <RouterProvider router={router} />
        </AppRoot>
      </QueryClientProvider>
    </AppProvider>
    <DemoSwitch router={router} />
  </StrictMode>,
);
