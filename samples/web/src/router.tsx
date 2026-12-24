import { routerNonce } from "@aronia-cms/tanstack-start";
import { createRouter } from "@tanstack/react-router";
import { ErrorPage, NotFoundPage } from "./components/StatusPages";
import { routeTree } from "./routeTree.gen";

export function getRouter() {
  return createRouter({
    routeTree,
    // Marks the router's own scripts, which the pages' Content-Security-Policy (server.ts) then allows.
    ssr: routerNonce(),
    scrollRestoration: true,
    defaultNotFoundComponent: NotFoundPage,
    defaultErrorComponent: ErrorPage,
  });
}

declare module "@tanstack/react-router" {
  interface Register {
    router: ReturnType<typeof getRouter>;
  }
}
