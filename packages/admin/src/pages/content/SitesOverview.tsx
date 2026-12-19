// Content under All sites (docs/spec/13-admin.md#the-admin-follows-the-chosen-site): pages, menus and site settings
// belong to one site, so Content shows no page tree there. It shows a card per site the person reads, in sites.list's
// order: its name and host, its locales, its root page (sites.tree, one item) and how many changesets touching it wait
// for review (changesets.list's `site` and `state`). Open chooses the site for the whole admin, which shows its tree.
// No counts of pages or entries: nothing in the API gives them cheaply, and nothing here needs them.
import { useQuery } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useAccess, useApp, useSite, useWorkingIn } from "../../app.js";
import { useBreadcrumbs } from "../../components/frame.js";
import { Icon } from "../../components/icons.js";
import { ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, PageHeader } from "../../components/ui.js";
import { useMediaQuery } from "../../editor/preview/layout.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { hostOf, siteLabel } from "../../model/site.js";

type Site = ReturnType<typeof useSite>["sites"][number];

/** The most changesets a card counts (more shows as "20+"). */
const REVIEW_LIMIT = 20;

/** The sites the person reads (access.mine's `sites`, as the switcher decides All sites), in sites.list's order. */
function useReadableSites(): readonly Site[] {
  const { sites } = useSite();
  const access = useAccess();
  const readable = access.data?.sites;
  if (!readable || readable.length === 0) return sites;
  return sites.filter((s) => readable.some((r) => r.site === s.id));
}

export function SitesOverview() {
  const { t } = useI18n();
  const sites = useReadableSites();
  // On a phone the index is the Content menu above the page, not beside it.
  const phone = useMediaQuery("(max-width: 760px)");
  useDocumentTitle(t("content.sites.nav"));
  useBreadcrumbs([{ label: t("nav.content"), to: "/content" }, { label: t("content.sites.nav") }]);
  return (
    <div className="sites-overview" data-testid="sites-overview">
      <PageHeader title={t("content.sites.title")} lede={phone ? t("content.sites.ledePhone") : t("content.sites.lede")} />
      <ul className="site-cards">
        {sites.map((site) => (
          <li key={site.id}>
            <SiteCard site={site} />
          </li>
        ))}
      </ul>
      <p className="content-hint muted">{t("content.sites.openHint")}</p>
    </div>
  );
}

function SiteCard({ site }: { site: Site }) {
  const i18n = useI18n();
  const { t, lang } = i18n;
  const { api } = useApp();
  const { setSite } = useSite();
  const { changeset, checking } = useWorkingIn();
  const navigate = useNavigate();
  const name = siteLabel(site, lang);
  const heading = `site-card-${site.id}`;
  // The root page: the tree's first page at the top level, in the tab's layer and the site's default locale.
  const root = useQuery({
    queryKey: ["content", "site-root", site.id, changeset],
    enabled: !checking,
    queryFn: () => api.call("sites.tree", { site: site.id, depth: 0, limit: 1, ...(site.defaultLocale ? { locale: site.defaultLocale } : {}), ...(changeset ? { changeset } : {}) }),
  });
  // Waiting for review: the changesets in review that touch the site (as Home's and the Changesets list's `site`).
  const review = useQuery({
    queryKey: ["changesets", "sites-overview", site.id],
    queryFn: () => api.call("changesets.list", { state: "in_review", site: site.id, limit: REVIEW_LIMIT }),
  });
  const page = root.data?.items[0];
  const waiting = review.data?.items.length ?? 0;
  const more = (review.data?.next ?? null) !== null;
  const open = () => {
    setSite(site.id);
    void navigate({ to: "/content", search: {} });
    focusNewHeading();
  };
  return (
    <section className="panel site-card" aria-labelledby={heading} data-testid={`site-card-${site.id}`}>
      <header className="site-card-head">
        <span className="site-card-mark" aria-hidden="true">
          <Icon name="site" />
        </span>
        <div className="site-card-name">
          <h2 id={heading} className="site-card-title">
            {name}
          </h2>
          {site.origin !== null ? <span className="site-card-host">{hostOf(site.origin)}</span> : null}
        </div>
        <span className="site-card-locales">
          <span className="visually-hidden">{t("content.sites.locales", { locales: i18n.list(site.locales.map((l) => i18n.languageName(l, true))) })}</span>
          {site.locales.map((l) => (
            <span key={l} className="locale-status" aria-hidden="true">
              {l.toUpperCase()}
            </span>
          ))}
        </span>
      </header>
      <div className="site-card-root" data-testid="site-card-root" aria-busy={root.isPending}>
        <span className="site-card-root-icon" aria-hidden="true">
          <Icon name="content" />
        </span>
        {root.isError ? (
          <ProblemNotice error={root.error} />
        ) : root.isPending ? (
          <span className="muted">{t("common.loading")}</span>
        ) : page ? (
          <span className="site-card-root-text">
            <span className="site-card-root-title">{page.title ?? t("entry.untitled")}</span>
            <span className="muted">{t("content.sites.root")}</span>
          </span>
        ) : (
          <span className="muted">{t("content.sites.noRoot")}</span>
        )}
      </div>
      <div className="site-card-meta" data-testid="site-card-review">
        {review.isError ? (
          <ProblemNotice error={review.error} />
        ) : review.isPending ? null : waiting > 0 ? (
          <Badge tone="accent">
            <Icon name="review" />
            {more ? t("content.sites.reviewMore", { count: waiting }) : t("content.sites.review", { count: waiting })}
          </Badge>
        ) : (
          <Badge>{t("content.sites.noReview")}</Badge>
        )}
      </div>
      <footer className="site-card-foot">
        <Button variant="primary" onPress={open} data-testid={`open-site-${site.id}`}>
          {t("content.sites.open", { site: name })}
        </Button>
      </footer>
    </section>
  );
}

/**
 * After Open the path stays /content and the page tree takes the overview's place: the shell's focus on a new page's
 * heading follows paths only, so move focus to the tree's heading here, once it shows.
 */
function focusNewHeading() {
  const before = document.querySelector("main h1");
  let tries = 0;
  const step = () => {
    const heading = document.querySelector<HTMLElement>("main h1");
    if ((!heading || heading === before) && tries++ < 40) {
      setTimeout(step, 25);
      return;
    }
    if (!heading || heading === before) return;
    if (!heading.hasAttribute("tabindex")) heading.setAttribute("tabindex", "-1");
    heading.focus();
  };
  setTimeout(step, 0);
}
