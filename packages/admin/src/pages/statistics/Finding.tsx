// One finding (docs/spec/10-platform.md#statistics) in words: what was counted, what it is, why it matters. Terms and
// addresses were typed by strangers, so they are only ever shown as text.
import { useSite } from "../../app.js";
import { useI18n } from "../../i18n/i18n.js";
import type { MessageKey } from "../../i18n/types.js";
import type { Finding } from "../../model/statistics.js";
import type { ReactNode } from "react";

const UNITS = { searches: "stats.unit.searches", requests: "stats.unit.requests", views: "stats.unit.views", fetches: "stats.unit.fetches" } as const satisfies { [unit: string]: MessageKey };

/** What a finding is about, plainly: the search, the address or the page's title. */
export function useFindingName(): (finding: Finding) => string {
  const { t } = useI18n();
  return (f) => f.term ?? f.path ?? f.entry?.title ?? t("entry.untitled");
}

/** What a finding says, why it matters, and what was counted. */
function useFindingWords(f: Finding, site: string | null): { what: ReactNode; why: ReactNode; language: string | null; unit: string } {
  const { t, rich, day } = useI18n();
  const language = useOtherLanguage(site)(f.locale);
  const title = f.entry?.title ?? t("entry.untitled");
  const path = <code>{f.path}</code>;
  const term = <span className="stats-term">{f.term}</span>;
  const closest = f.suggestion ? [t("stats.finding.closest", { title: f.suggestion.title ?? t("entry.untitled") })] : [];
  let what: ReactNode;
  let why: ReactNode;
  switch (f.kind) {
    case "searchWithoutResults":
      what = rich("stats.finding.searchWithoutResults", { term });
      why = t("stats.finding.searchWithoutResults.why");
      break;
    case "searchFewClicks":
      what = rich("stats.finding.searchFewClicks", { term });
      why = `${t("stats.finding.results", { count: f.results ?? 0 })} ${t("stats.finding.clicks", { count: f.clicks ?? 0 })}`;
      break;
    case "missingPage":
      what = rich("stats.finding.missingPage", { path });
      why = [t("stats.finding.missingPage.why"), ...closest].join(" ");
      break;
    case "changedSinceAiSearch":
      what = t("stats.finding.changedSinceAiSearch", { title });
      why = [
        ...(f.published ? [t("stats.finding.published", { date: day(f.published, "long") })] : []),
        ...(f.lastAiSearchFetch ? [t("stats.finding.lastFetched", { bot: f.lastAiSearchFetch.bot, date: day(f.lastAiSearchFetch.at, "long") })] : []),
      ].join(" ");
      break;
    case "missingForAi":
      what = rich("stats.finding.missingForAi", { path });
      why = closest.join(" ");
      break;
    case "notUpdated":
      what = title;
      why = f.published ? t("stats.finding.lastPublished", { date: day(f.published, "long") }) : null;
      break;
    default:
      // A kind made after this admin: what the core says of it.
      what = f.term ?? (f.path !== undefined && f.path !== null ? path : title);
      why = null;
  }
  const unit = UNITS[f.unit as keyof typeof UNITS];
  return { what, why, language, unit: unit ? t(unit, { count: f.count }) : f.unit };
}

export function FindingText({ finding, site }: { finding: Finding; site: string | null }) {
  const { number } = useI18n();
  const { what, why, language, unit } = useFindingWords(finding, site);
  return (
    <>
      <p className="stats-count">
        <strong>{number(finding.count)}</strong> <span>{unit}</span>
      </p>
      <div className="row-main">
        <p className="stats-finding-title">{what}</p>
        <p className="row-meta">
          {language ? <span>{language}</span> : null}
          {why ? <span>{why}</span> : null}
        </p>
      </div>
    </>
  );
}

/** A finding as a row of the panel: what it is, and under it what was counted and on which site. */
export function FindingLine({ finding, site, where }: { finding: Finding; site: string | null; where: string | null }) {
  const { number } = useI18n();
  const { what, language, unit } = useFindingWords(finding, site);
  return (
    <span className="today-text">
      <span className="today-title">{what}</span>
      <span className="today-line">
        <span>
          {number(finding.count)} {unit}
        </span>
        {language ? <span>{language}</span> : null}
        {where ? <span>{where}</span> : null}
      </span>
    </span>
  );
}

/** A locale's name where it isn't the site's own, so what isn't in the usual language says so and the rest stays short. */
export function useOtherLanguage(site: string | null): (locale: string | null) => string | null {
  const { languageName } = useI18n();
  const usual = useSite().sites.find((s) => s.id === site)?.defaultLocale;
  return (locale) => (locale === null || usual === undefined || locale === usual ? null : languageName(locale));
}
