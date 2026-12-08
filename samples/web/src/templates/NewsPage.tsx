import { createContext, useContext } from "react";
import type { NewsPage as NewsPageEntry, Schema } from "../aronia.gen";
import type { LatestArticle } from "../server/articles";
import { formatDate } from "./ArticlePage";
import { useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";

/** The newest articles, loaded beside the news page by the route (a Query API listing). */
export const LatestArticles = createContext<readonly LatestArticle[]>([]);

/** The page articles are mounted under, with the newest articles. */
export function NewsPage({ entry }: TemplateProps<Schema, "newsPage">) {
  const { heading, intro } = entry.fields;
  const articles = useContext(LatestArticles);
  const editable = useEditable();
  return (
    <article>
      <h1 {...editable(entry, "heading")}>{heading}</h1>
      {intro !== null && (
        <p className="summary" {...editable(entry, "intro")}>
          {intro}
        </p>
      )}
      {articles.length > 0 && (
        <ul className="latest">
          {articles.map((article) => (
            <li key={article.id}>
              {/* Each article is an entry of its own: clicking its heading in preview opens it in the admin. */}
              <a href={article.sys.url ?? "#"} {...editable(article, "heading")}>
                {article.fields.heading}
              </a> <time dateTime={article.fields.publishedOn}>{formatDate(article.fields.publishedOn)}</time>
            </li>
          ))}
        </ul>
      )}
    </article>
  );
}

NewsPage.head = (entry: NewsPageEntry): TemplateHead => ({ description: entry.fields.intro });
