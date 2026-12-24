import { createContext, useContext } from "react";
import { FieldHint, RichText, useEditable, usePreview, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { LandingPage as LandingPageEntry, Schema } from "../aronia.gen";
import { ArticleCard } from "../components/ArticleCard";
import { Breadcrumbs } from "../components/Breadcrumbs";
import { SiteChromeContext } from "../components/Chrome";
import { wordsOf } from "../i18n";
import type { SectionNav } from "../server/navigation";
import { LatestArticles } from "./NewsPage";

/** The page's section and the pages below it, read from the tree by the route (null when the section has none). */
export const SectionNavContext = createContext<SectionNav | null>(null);

/**
 * A page in the site's tree. The front page (the root: no breadcrumbs) opens with the company's line and shows the
 * newest journal articles under its text; the pages under it are text pages, with their section's pages beside the
 * text when it has any (About: the workshop and careers).
 */
export function LandingPage({ entry, page }: TemplateProps<Schema, "landingPage">) {
  const { heading, summary, body } = entry.fields;
  const editable = useEditable();
  const preview = usePreview() !== null;
  const nav = useContext(SectionNavContext);
  if (page.breadcrumbs.length === 0) return <FrontPage entry={entry} />;
  return (
    <article className="text-page">
      <header className="page-header">
        <Breadcrumbs crumbs={page.breadcrumbs} locale={entry.locale} />
        <h1 {...editable(entry, "heading")}>{heading}<FieldHint of={entry} field="heading" /></h1>
        {(summary !== null || preview) && (
          <p className="summary" {...editable(entry, "summary")}>{summary}<FieldHint of={entry} field="summary" /></p>
        )}
      </header>
      <div className={nav !== null ? "page-layout has-aside" : "page-layout"}>
        <div className="body prose" {...editable(entry, "body")}>
          <RichText value={body} />
          <FieldHint of={entry} field="body" />
        </div>
        {nav !== null && <SectionNavigation nav={nav} current={entry.id} locale={entry.locale} />}
      </div>
    </article>
  );
}

/** The section's page and the pages below it, in the tree's order; the page being read is marked. */
function SectionNavigation({ nav, current, locale }: { nav: SectionNav; current: string; locale: string }) {
  const words = wordsOf(locale);
  const link = (page: SectionNav["root"]) =>
    page.href === null ? (
      page.title
    ) : (
      <a href={page.href} {...(page.id === current ? { "aria-current": "page" as const } : {})}>
        {page.title}
      </a>
    );
  return (
    <nav className="section-nav" aria-labelledby="section-nav-title">
      <p className="eyebrow">{words.inThisSection}</p>
      <h2 id="section-nav-title">{link(nav.root)}</h2>
      <ul>
        {nav.pages.map((page) => (
          <li key={page.id}>{link(page)}</li>
        ))}
      </ul>
    </nav>
  );
}

function FrontPage({ entry }: { entry: LandingPageEntry }) {
  const { heading, summary, body } = entry.fields;
  const editable = useEditable();
  const preview = usePreview() !== null;
  const words = wordsOf(entry.locale);
  const articles = useContext(LatestArticles).slice(0, 3);
  const journal = useContext(SiteChromeContext)?.journal ?? null;
  return (
    <div className="front">
      <section className="front-intro">
        <div className="front-intro-inner">
          <h1 className="front-name" {...editable(entry, "heading")}>
            {heading}
            <FieldHint of={entry} field="heading" />
          </h1>
          {(summary !== null || preview) && (
            <p className="front-line" {...editable(entry, "summary")}>
              {summary}
              <FieldHint of={entry} field="summary" />
            </p>
          )}
          <div className="body prose" {...editable(entry, "body")}>
            <RichText value={body} />
            <FieldHint of={entry} field="body" />
          </div>
        </div>
      </section>
      {articles.length > 0 && (
        <section className="latest" aria-labelledby="latest-heading">
          <div className="section-head">
            <h2 id="latest-heading">{words.fromTheJournal}</h2>
            {journal !== null && <a href={journal}>{words.allArticles}</a>}
          </div>
          <ul className="cards">
            {articles.map((article) => (
              <li key={article.id}>
                <ArticleCard article={article} />
              </li>
            ))}
          </ul>
        </section>
      )}
    </div>
  );
}

LandingPage.head = (entry: LandingPageEntry): TemplateHead => ({ description: entry.fields.summary });
