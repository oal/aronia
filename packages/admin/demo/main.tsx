// The admin demonstration (`pnpm --filter @aronia-cms/admin build:demo`, into artifacts/admin-demo): the real admin, its
// router and pages, on the fake host the stories use (testing/fakeHost.tsx), answered by demo/host.ts from content kept
// in memory. It opens on the entry editor with "A weekend in Bergen" in the changeset "Spring issue"; the changeset
// Claude asked Ingrid to review is a click away (the admin's own Changesets, or the demo's switch). The preview pane
// frames demo/public/preview, which asks this page for the draft it shows over a BroadcastChannel (demo/preview.ts).
// `?scene=<name>` opens it at one part of the admin instead, without the switch (demo/scenes.ts): the website's docs
// frame those. Everything here is demonstration content. The app never imports demo/.
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createMemoryHistory, RouterProvider } from "@tanstack/react-router";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { AppProvider, AppRoot } from "../src/app.js";
import { TIPS, writeTips } from "../src/model/tips.js";
import { createAdminRouter } from "../src/router.js";
import { fakeHost, servicesFor, type FakeHost } from "../testing/fakeHost.js";
import { FORMS_EXTENSION, serveFormsExtension } from "../testing/formsExtension.js";
import { people } from "../testing/fixtures.js";
import { ids, ingrid } from "./content.js";
import { DemoSwitch, editorPath } from "./DemoSwitch.js";
import { demoHost } from "./host.js";
import { offlineDemo } from "./offline.js";
import { servePreview } from "./preview.js";
import { libraryWorld, sceneOf, assistantWorld, assistantWorldConfig } from "./scenes.js";
import "../src/styles.css";
import "./demo.css";

serveFormsExtension();

const scene = sceneOf(window.location.search);
const library = scene?.world === "library" || scene?.world === "library-closed" || scene?.world === "assistant";
const withAssistant = scene?.world === "assistant";

// Every load starts the same: working in Spring issue on the journal (in the shared draft in the library), with
// the drawer closed.
try {
  if (library) sessionStorage.removeItem("aronia:working-in");
  else sessionStorage.setItem("aronia:working-in", ids.springIssue);
  sessionStorage.removeItem("aronia:site");
  sessionStorage.removeItem("aronia:translation");
  // The drawer closed, as the first time.
  localStorage.removeItem(`aronia:drawer:${ingrid.id}`);
  // No tips: the docs' pictures show the admin as it is every day.
  for (const id of [ingrid.id, people.ola.id]) writeTips(id, TIPS);
} catch {
  // Without storage the editor follows the address's changeset.
}

const { handler, store } = demoHost({ others: scene?.others === true });
// A call no demonstration host answers (or a "Not found" from one of them) is a feature the demo doesn't carry: the
// wrapper says so, instead of showing the real admin's "Not found".
const formOptions = scene?.forms ?? (scene?.world === "library-closed" ? { noPermission: true } : undefined);
const host = fakeHost(offlineDemo(withAssistant ? assistantWorld() : library ? libraryWorld(formOptions ? { forms: formOptions } : {}) : handler));
const user = library ? { id: people.ola.id, name: people.ola.name } : { id: ingrid.id, name: ingrid.name };

/**
 * The session as the host's token endpoint would answer it for Ingrid (Ola in the library), stepped up for the next
 * hour (the fake host's own answers are Ola's, never stepped up). The clock is the real one, so relative times read as
 * now.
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
      user: { ...user, email: user.id },
      session: { method: "passkey", authenticatedAt: at, steppedUpAt: at, stepUpUntil: until },
    };
    return new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });
  }
  return host.fetch(input, init);
};
const demo: FakeHost = { ...host, fetch: sessionFetch, env: { ...host.env, fetch: sessionFetch, now: () => Date.now() } };

// Each load of the demo has its own store, so its preview pages talk on a channel of their own (a second tab is another
// demo). The preview page draws the journal's article: the library has none.
const channelId = crypto.randomUUID();
const previewUrl = library ? null : new URL(`preview/index.html#channel=${channelId}&token={token}`, window.location.href).toString();
const services = servicesFor(demo, { previewUrl, languages: ["en"], browserLanguages: ["en"], assistant: withAssistant ? assistantWorldConfig : null, extensions: [FORMS_EXTENSION] });
const queries = new QueryClient({ defaultOptions: { queries: { staleTime: 0, retry: false, refetchOnWindowFocus: false } } });
const router = createAdminRouter(createMemoryHistory({ initialEntries: [`/admin${scene?.path ?? editorPath}`] }));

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
    {scene ? null : <DemoSwitch router={router} />}
  </StrictMode>,
);
