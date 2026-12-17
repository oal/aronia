import { createRouter, stringifySearchWith } from "@tanstack/react-router";
import { ErrorPage, NotFoundPage } from "./components/StatusPages";
import { routeTree } from "./routeTree.gen";

export function getRouter() {
  return createRouter({
    routeTree,
    scrollRestoration: true,
    defaultNotFoundComponent: NotFoundPage,
    defaultErrorComponent: ErrorPage,
    // Plain strings in the query string. The router's default reads them as JSON, which would turn a search for "sour dough", in
    // quotes, into one without them.
    parseSearch: (search) => Object.fromEntries(new URLSearchParams(search)),
    stringifySearch: stringifySearchWith(String),
  });
}

declare module "@tanstack/react-router" {
  interface Register {
    router: ReturnType<typeof getRouter>;
  }
}
