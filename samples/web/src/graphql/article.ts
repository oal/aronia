import { graphql, type ResultOf } from "./index";

/** What the article page shows of its author: a whole entry, not the stub a REST resolve returns. */
export const AuthorCard = graphql(`
  fragment AuthorCard on Author {
    name
    bio
  }
`);

/**
 * The article page's details, read through GraphQL (docs/spec/07-frontend.md#two-ways-to-query-one-engine): its author
 * (expanded, with the bio) and its tags' labels. In production the client sends the trusted document's id, so a CDN
 * caches the GET; its cache tags join the page's. The site is a variable: the host serves two, and a root field reads the
 * site its arguments name.
 */
export const ArticleDetails = graphql(
  `
    query ArticleDetails($id: ID!, $site: String, $locale: String) {
      entry(id: $id, site: $site, locale: $locale) {
        __typename
        ... on Article {
          author {
            ...AuthorCard
          }
          tags {
            id
            label
          }
        }
      }
    }
  `,
  [AuthorCard],
);

/** The article's details as the page renders them. */
export type ArticleDetailsResult = ResultOf<typeof ArticleDetails>;
