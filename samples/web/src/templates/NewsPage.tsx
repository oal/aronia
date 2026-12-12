import { createContext, useContext } from "react";
import type { NewsPage as NewsPageEntry, Schema } from "../aronia.gen";
import type { LatestArticle } from "../server/articles";
import { ArticleCard } from "../components/ArticleCard";
import { Breadcrumbs } from "../components/Breadcrumbs";
import { wordsOf } from "../i18n";
import { useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";

/** The newest articles, loaded beside the journal and the front page by the route (a Query API listing). */
export const LatestArticles = createContext<readonly LatestArticle[]>([]);

/** The journal: the page articles are mounted under, with the newest articles. */
export function NewsPage({ entry, page }: TemplateProps<Schema, "newsPage">) {
  const { heading, intro } = entry.fields;
  const articles = useContext(LatestArticles);
  const editable = useEditable();
  return (
    <div className="listing">
      <header className="page-header">
        <Breadcrumbs crumbs={page.breadcrumbs} locale={entry.locale} />
        <h1 {...editable(entry, "heading")}>{heading}</h1>
        {intro !== null && (
          <p className="summary" {...editable(entry, "intro")}>
            {intro}
          </p>
        )}
      </header>
      {articles.length > 0 ? (
        <ul className="cards">
          {articles.map((article) => (
            <li key={article.id}>
              <ArticleCard article={article} headingLevel={2} />
            </li>
          ))}
        </ul>
      ) : (
        <p>{wordsOf(entry.locale).noArticles}</p>
      )}
    </div>
  );
}

NewsPage.head = (entry: NewsPageEntry): TemplateHead => ({ description: entry.fields.intro });
