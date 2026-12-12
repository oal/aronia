// Settings → Sites (docs/spec/13-admin.md#settings): each served site's locales, URL strategy and where it is public in
// this environment. Read only: origins, aliases and indexing come from the host's configuration per environment, never
// from the database (docs/adr/0029-site-host-names-in-configuration.md), so the page says where to change them.
import { useSite } from "../app.js";
import { Badge, Notice } from "../components/ui.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { siteLabel } from "../model/site.js";

const STRATEGIES: { readonly [strategy: string]: PlainKey } = {
  localePrefix: "settings.sites.strategy.localePrefix",
  localePrefixExceptDefault: "settings.sites.strategy.localePrefixExceptDefault",
  singleLocale: "settings.sites.strategy.singleLocale",
  hostPerLocale: "settings.sites.strategy.hostPerLocale",
};

/** The sites the host serves, as configured in this environment. */
export function SiteSettings() {
  const i18n = useI18n();
  const { t } = i18n;
  const { sites } = useSite();
  useDocumentTitle(t("settings.tab.sites"));
  return (
    <>
      <Notice tone="info">
        <p>{t("settings.sites.fromConfiguration")}</p>
      </Notice>
      {sites.map((site) => {
        const strategy = STRATEGIES[site.urlStrategy];
        // Each locale on its own host: its origin and aliases are its own (Aronia:Sites:{site}:Locales:{locale}).
        const perLocale = site.urlStrategy === "hostPerLocale";
        const missing = perLocale ? site.locales.filter((locale) => site.origins?.[locale] === undefined) : [];
        const headingId = `site-${site.id}-heading`;
        return (
          <section key={site.id} className="card settings-section" aria-labelledby={headingId}>
            <h2 id={headingId} className="section-title">
              {siteLabel(site)}
            </h2>
            <dl className="facts">
              <div>
                <dt>{t("settings.sites.id")}</dt>
                <dd className="mono">{site.id}</dd>
              </div>
              <div>
                <dt>{t("settings.sites.locales")}</dt>
                <dd>
                  {site.locales.map((locale, i) => (
                    <span key={locale}>
                      {i > 0 ? ", " : ""}
                      {i18n.languageName(locale)} <span className="mono muted">({locale})</span>
                      {locale === site.defaultLocale ? ` · ${t("settings.sites.default")}` : ""}
                    </span>
                  ))}
                </dd>
              </div>
              <div>
                <dt>{t("settings.sites.urlStrategy")}</dt>
                <dd>{strategy ? t(strategy) : <span className="mono">{site.urlStrategy}</span>}</dd>
              </div>
              {perLocale ? (
                site.locales.flatMap((locale) => {
                  const origin = site.origins?.[locale] ?? null;
                  const aliases = site.localeAliases?.[locale] ?? [];
                  return [
                    <div key={`${locale}-origin`}>
                      <dt>{t("settings.sites.localeOrigin", { locale })}</dt>
                      <dd>{origin !== null ? <span className="mono">{origin}</span> : <span className="muted">{t("settings.sites.noOrigin")}</span>}</dd>
                    </div>,
                    <div key={`${locale}-aliases`}>
                      <dt>{t("settings.sites.localeAliases", { locale })}</dt>
                      <dd>{aliases.length > 0 ? <span className="mono">{aliases.join(", ")}</span> : <span className="muted">{t("settings.sites.noAliases")}</span>}</dd>
                    </div>,
                  ];
                })
              ) : (
                <>
                  <div>
                    <dt>{t("settings.sites.origin")}</dt>
                    <dd>{site.origin !== null ? <span className="mono">{site.origin}</span> : <span className="muted">{t("settings.sites.noOrigin")}</span>}</dd>
                  </div>
                  <div>
                    <dt>{t("settings.sites.aliases")}</dt>
                    <dd>
                      {site.aliases.length > 0 ? (
                        <span className="mono">{site.aliases.join(", ")}</span>
                      ) : (
                        <span className="muted">{t("settings.sites.noAliases")}</span>
                      )}
                    </dd>
                  </div>
                </>
              )}
              <div>
                <dt>{t("settings.sites.indexable")}</dt>
                <dd>
                  {site.indexable ? <Badge tone="success">{t("settings.sites.indexable.yes")}</Badge> : <Badge>{t("settings.sites.indexable.no")}</Badge>}
                </dd>
              </div>
            </dl>
            {perLocale ? (
              missing.length > 0 ? (
                <Notice tone="warning">
                  {missing.map((locale) => (
                    <p key={locale}>{t("settings.sites.localeOriginMissing", { locale, key: `Aronia:Sites:${site.id}:Locales:${locale}:Origin` })}</p>
                  ))}
                </Notice>
              ) : null
            ) : site.origin === null ? (
              <Notice tone="warning">
                <p>{t("settings.sites.originMissing", { key: `Aronia:Sites:${site.id}:Origin` })}</p>
              </Notice>
            ) : null}
            <p className="section-text muted">{t("settings.sites.keys", { prefix: `Aronia:Sites:${site.id}` })}</p>
          </section>
        );
      })}
    </>
  );
}
