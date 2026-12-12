import { useContext } from "react";
import { RichText, useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { LandingPage as LandingPageEntry, Schema } from "../aronia.gen";
import { ArticleCard } from "../components/ArticleCard";
import { Breadcrumbs } from "../components/Breadcrumbs";
import { SiteChromeContext } from "../components/Chrome";
import { wordsOf } from "../i18n";
import { LatestArticles } from "./NewsPage";

/**
 * A page in the site's tree. The front page (the root: no breadcrumbs) opens with the company's line and shows the
 * newest journal articles under its text; the pages under it are text pages.
 */
export function LandingPage({ entry, page }: TemplateProps<Schema, "landingPage">) {
  const { heading, summary, body } = entry.fields;
  const editable = useEditable();
  if (page.breadcrumbs.length === 0) return <FrontPage entry={entry} />;
  return (
    <article className="text-page">
      <header className="page-header">
        <Breadcrumbs crumbs={page.breadcrumbs} locale={entry.locale} />
        <h1 {...editable(entry, "heading")}>{heading}</h1>
        {summary !== null && <p className="summary" {...editable(entry, "summary")}>{summary}</p>}
      </header>
      <div className="body prose" {...editable(entry, "body")}>
        <RichText value={body} />
      </div>
    </article>
  );
}

function FrontPage({ entry }: { entry: LandingPageEntry }) {
  const { heading, summary, body } = entry.fields;
  const editable = useEditable();
  const words = wordsOf(entry.locale);
  const articles = useContext(LatestArticles).slice(0, 3);
  const journal = useContext(SiteChromeContext)?.fields.newsPage.sys.url ?? null;
  return (
    <div className="front">
      <section className="front-intro">
        <div className="front-intro-inner">
          <h1 className="front-name" {...editable(entry, "heading")}>
            {heading}
          </h1>
          {summary !== null && (
            <p className="front-line" {...editable(entry, "summary")}>
              {summary}
            </p>
          )}
          <div className="body prose" {...editable(entry, "body")}>
            <RichText value={body} />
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
