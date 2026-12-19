import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { RouterProvider } from "@tanstack/react-router";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { authoringFor, previewCheckerFor, previewResolverFor, uploaderFor } from "./api.js";
import { AppProvider, AppRoot, type AppServices } from "./app.js";
import { assistantClientFor } from "./assistant/wire.js";
import { readConfig } from "./config.js";
import { faviconsFor } from "./model/favicons.js";
import { createAdminRouter } from "./router.js";
import { browserEnvironment, Session, SignInRequired } from "./session.js";
import "./styles.css";

const env = browserEnvironment();
const session = new Session(env);
const services: AppServices = {
  session,
  api: authoringFor(session),
  config: readConfig(),
  navigate: env.navigate,
  browserLanguages: navigator.languages.length > 0 ? navigator.languages : [navigator.language],
  upload: uploaderFor(session),
  resolvePreview: previewResolverFor(),
  checkPreview: previewCheckerFor(),
  assistant: assistantClientFor(session),
  favicons: faviconsFor(),
};
const queries = new QueryClient({
  defaultOptions: {
    // Review state is read again whenever the page comes back into view (after a step-up, another tab's edit).
    queries: { staleTime: 0, refetchOnWindowFocus: true, retry: (count, error) => !(error instanceof SignInRequired) && count < 1 },
  },
});
const router = createAdminRouter();

// Sign in first (or get sent to the sign-in page), then render.
session
  .refresh()
  .then(() => {
    createRoot(document.getElementById("root")!).render(
      <StrictMode>
        <AppProvider services={services}>
          <QueryClientProvider client={queries}>
            <AppRoot>
              <RouterProvider router={router} />
            </AppRoot>
          </QueryClientProvider>
        </AppProvider>
      </StrictMode>,
    );
  })
  .catch((error: unknown) => {
    if (error instanceof SignInRequired) return;
    const root = document.getElementById("root")!;
    root.textContent = `Can't start: ${error instanceof Error ? error.message : String(error)}`;
  });
