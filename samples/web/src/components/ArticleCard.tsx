import { Image, useEditable } from "@aronia-cms/tanstack-start";
import { presets } from "../presets";
import { formatDate, wordsOf } from "../i18n";
import type { LatestArticle } from "../server/articles";

/**
 * An article in a listing: its lead image, kind, heading, summary and date. Each article is an entry of its own, so in
 * preview clicking its heading opens it in the admin. The whole card is one link (the heading's), stretched over the
 * card in CSS, so a keyboard stops once per card.
 */
export function ArticleCard({ article, headingLevel = 3 }: { article: LatestArticle; headingLevel?: 2 | 3 }) {
  const editable = useEditable();
  const { heading, summary, publishedOn, kind, hero } = article.fields;
  const words = wordsOf(article.locale);
  const shownKind = kind ?? "story";
  const Heading = headingLevel === 2 ? "h2" : "h3";
  return (
    <article className="card">
      <div className="card-media">
        <Image asset={hero} preset={presets.card} sizes="(min-width: 64rem) 22rem, (min-width: 40rem) 45vw, 100vw" alt="" />
      </div>
      <div className="card-body">
        <p className="eyebrow">{words.kinds[shownKind]}</p>
        <Heading className="card-title">
          <a href={article.sys.url ?? "#"} {...editable(article, "heading")}>
            {heading}
          </a>
        </Heading>
        {summary !== null && <p className="card-summary">{summary}</p>}
        <p className="meta">{publishedOn && <time dateTime={publishedOn}>{formatDate(publishedOn, article.locale)}</time>}</p>
      </div>
    </article>
  );
}
