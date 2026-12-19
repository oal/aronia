// The sites a changeset touches (changesets.list's and changesets.get's `sites`: its entries' sites, shared entries belong
// to none), by name in the UI language with each site's mark, for an install with more than one site
// (docs/spec/13-admin.md#changesets).
import { useSite } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { siteLabelOf } from "../model/site.js";
import { Icon } from "./icons.js";
import { SiteMark } from "./SiteMark.js";

/** The sites' names as chips, with "Touches …" for screen readers; nothing with one site served, or none touched. */
export function ChangesetSites({ sites: touched }: { sites: readonly string[] | undefined }) {
  const i18n = useI18n();
  const { sites } = useSite();
  if (sites.length <= 1 || !touched || touched.length === 0) return null;
  const named = touched.map((id) => ({ id, name: siteLabelOf(sites, id, i18n.lang), site: sites.find((s) => s.id === id) }));
  return (
    <span className="changeset-sites" data-testid="changeset-sites">
      <span className="visually-hidden">{i18n.t("changesets.sites", { sites: i18n.list(named.map((n) => n.name)) })}</span>
      {named.map(({ id, name, site }) => (
        <span key={id} className="chip chip-site" aria-hidden="true">
          {/* A site the host no longer serves has no mark: the generic one. */}
          {site ? <SiteMark site={site} label={name} size="chip" /> : <Icon name="site" />}
          {name}
        </span>
      ))}
    </span>
  );
}
