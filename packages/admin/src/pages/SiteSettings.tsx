// Settings → Sites (docs/spec/13-admin.md#settings): each served site's name, locales, URL strategy, where it is public
// in this environment and where the admin previews it (sites.list's `preview`, per locale with a host per locale). Read only: origins, aliases and indexing come from the host's configuration per environment, never
// from the database (docs/adr/0029-site-host-names-in-configuration.md), so the page says where to change them.
import { useSite } from "../app.js";
import { Badge, Notice } from "../components/ui.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { previewTemplateOf, siteLabel } from "../model/site.js";

const STRATEGIES: { readonly [strategy: string]: PlainKey } = {
  localePrefix: "settings.sites.strategy.localePrefix",
  localePrefixExceptDefault: "settings.sites.strategy.localePrefixExceptDefault",
  singleLocale: "settings.sites.strategy.singleLocale",
  hostPerLocale: "settings.sites.strategy.hostPerLocale",
};

/** The sites the host serves, as configured in this environment. */
export function SiteSettings() {
  const i18n = useI18n();
  const { t, lang } = i18n;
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
        // Where the admin can't preview it (a locale of it, with a host per locale).
        const noPreview = (perLocale ? site.locales : [null]).filter((locale) => previewTemplateOf(site, locale) === null);
        const headingId = `site-${site.id}-heading`;
        return (
          <section key={site.id} className="card settings-section" aria-labelledby={headingId}>
            <h2 id={headingId} className="section-title">
              {siteLabel(site, lang)}
            </h2>
            <dl className="facts">
              <div>
                <dt>{t("settings.sites.id")}</dt>
                <dd className="mono">{site.id}</dd>
              </div>
              <div>
                <dt>{t("settings.sites.label")}</dt>
                <dd>{site.labels?.[lang] ?? site.label ?? <span className="muted">{t("settings.sites.noLabel")}</span>}</dd>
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
              {perLocale ? (
                site.locales.map((locale) => (
                  <div key={`${locale}-preview`}>
                    <dt>{t("settings.sites.localePreview", { locale })}</dt>
                    <dd>
                      <PreviewAddress template={site.previews?.[locale] ?? null} />
                    </dd>
                  </div>
                ))
              ) : (
                <div>
                  <dt>{t("settings.sites.preview")}</dt>
                  <dd>
                    <PreviewAddress template={site.preview ?? null} />
                  </dd>
                </div>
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
            {noPreview.length > 0 ? (
              <Notice tone="warning">
                {noPreview.map((locale) =>
                  locale === null ? (
                    <p key="site">{t("settings.sites.previewMissing", { key: `Aronia:Sites:${site.id}:PreviewUrl` })}</p>
                  ) : (
                    <p key={locale}>{t("settings.sites.localePreviewMissing", { locale, key: `Aronia:Sites:${site.id}:Locales:${locale}:PreviewUrl` })}</p>
                  ),
                )}
              </Notice>
            ) : null}
            <p className="section-text muted">{t("settings.sites.keys", { prefix: `Aronia:Sites:${site.id}` })}</p>
          </section>
        );
      })}
    </>
  );
}

/** A preview template as sites.list gives it: `{token}` stands where the token goes; a path alone opens on the CMS's address. */
function PreviewAddress({ template }: { template: string | null }) {
  const { t } = useI18n();
  if (template === null || !template.includes("{token}")) return <span className="muted">{t("settings.sites.noPreview")}</span>;
  return (
    <>
      <span className="mono">{template}</span>
      {template.startsWith("/") ? <span className="muted"> ({t("settings.sites.previewHere")})</span> : null}
    </>
  );
}
