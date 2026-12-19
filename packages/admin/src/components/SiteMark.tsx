// A site's mark (docs/spec/13-admin.md#structure), in the site switcher, on Content's site cards and in the changeset site
// chips: the site's favicon once it has loaded from the site's origin, its letters in its tint until then and when it
// doesn't. Both are the same size, so nothing moves when the favicon comes. Decorative: the site's name is always beside.
import { useEffect, useSyncExternalStore } from "react";
import { useApp } from "../app.js";
import { markOrigin, siteLetters, siteTint, type MarkedSite } from "../model/siteMark.js";
import { Icon } from "./icons.js";

/** `chip` in a changeset's site chips, `sm` in the switcher, `lg` on a site card. */
export type SiteMarkSize = "chip" | "sm" | "lg";

/** An origin's favicon once it has loaded, else null (looking for it the first time an origin is asked for). */
export function useFavicon(origin: string | null): string | null {
  const { favicons } = useApp();
  useEffect(() => {
    if (origin !== null) favicons.want(origin);
  }, [favicons, origin]);
  const read = () => (origin === null ? null : favicons.get(origin));
  return useSyncExternalStore((listener) => favicons.subscribe(listener), read, read);
}

/** A site's mark; `label` is the name beside it (`siteLabel` in the UI language), which the letters come from. */
export function SiteMark({ site, label, size = "sm" }: { site: MarkedSite; label: string; size?: SiteMarkSize }) {
  const favicon = useFavicon(markOrigin(site));
  if (favicon !== null)
    return (
      <span className={`site-mark site-mark-${size} site-mark-favicon`} data-mark="favicon" aria-hidden="true">
        <img src={favicon} alt="" />
      </span>
    );
  const letters = siteLetters(label);
  return (
    <span className={`site-mark site-mark-${size} site-tint-${siteTint(site.id)}`} data-mark="letters" data-letters={Array.from(letters).length} aria-hidden="true">
      {letters}
    </span>
  );
}

/** All sites' mark: neutral, no site's colour. */
export function AllSitesMark({ size = "sm" }: { size?: SiteMarkSize }) {
  return (
    <span className={`site-mark site-mark-${size} site-mark-all`} data-mark="all" aria-hidden="true">
      <Icon name="site" />
    </span>
  );
}
