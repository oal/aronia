import { useMatch, useRouterState } from "@tanstack/react-router";
import { localeOfPath } from "./words";

/** The locale of the page being shown: its entry's, else the address's. */
export function useLocale(): string {
  const page = useMatch({ from: "/$", shouldThrow: false })?.loaderData?.page;
  const path = useRouterState({ select: (state) => state.location.pathname });
  return page?.entry.locale ?? localeOfPath(path);
}
