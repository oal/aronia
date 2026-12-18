// The sites a changeset touches (changesets.list's and changesets.get's `sites`: its entries' sites, shared entries belong
// to none), by name in the UI language, for an install with more than one site (docs/spec/13-admin.md#changesets).
import { useSite } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { siteLabelOf } from "../model/site.js";
import { Icon } from "./icons.js";

/** The sites' names as chips, with "Touches …" for screen readers; nothing with one site served, or none touched. */
export function ChangesetSites({ sites: touched }: { sites: readonly string[] | undefined }) {
  const i18n = useI18n();
  const { sites } = useSite();
  if (sites.length <= 1 || !touched || touched.length === 0) return null;
  const names = touched.map((id) => siteLabelOf(sites, id, i18n.lang));
  return (
    <span className="changeset-sites" data-testid="changeset-sites">
      <span className="visually-hidden">{i18n.t("changesets.sites", { sites: i18n.list(names) })}</span>
      {names.map((name) => (
        <span key={name} className="chip chip-site" aria-hidden="true">
          <Icon name="site" />
          {name}
        </span>
      ))}
    </span>
  );
}
