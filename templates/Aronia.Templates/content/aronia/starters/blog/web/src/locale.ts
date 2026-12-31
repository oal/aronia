import { useMatch, useRouterState } from "@tanstack/react-router";
import { localeOfPath, usesHostLocale, type Locale } from "./words";

/** The locale of the page being shown: its entry's, else the root menu's on a host per locale, else the address's. */
export function useLocale(): Locale {
  const data = useMatch({ from: "/$", shouldThrow: false })?.loaderData;
  const page = data?.kind === "page" ? data.page : undefined;
  const root = useMatch({ from: "__root__", shouldThrow: false })?.loaderData;
  const path = useRouterState({ select: (state) => state.location.pathname });
  return (page?.route.locale as Locale | undefined) ?? (usesHostLocale ? root?.locale : undefined) ?? localeOfPath(path);
}
