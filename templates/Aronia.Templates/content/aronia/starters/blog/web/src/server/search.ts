import { createServerFn } from "@tanstack/react-start";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { cms } from "./cms";
import { cardFields, countTags, type PostCard } from "./posts";

export const maxQueryLength = 100;

/** The search page's posts (null before a search), and the tag cloud under them. */
export const searchPosts = createServerFn({ method: "GET" })
  .validator((q: string) => String(q))
  .handler(({ data: q }) =>
    withRequest(cms, async (client, preview) => {
      const tags = await countTags(client);
      let posts: PostCard[] | null = q === "" ? null : [];
      let more = false;
      // Nothing the form sends is longer or has a NUL, but an address can: those find nothing.
      if (q !== "" && q.length <= maxQueryLength && !q.includes("\0")) {
        // Best match first: headings weigh more than the [Searchable] fields.
        const found = await client.search(q, { type: "post", select: cardFields, limit: 12 });
        posts = found.items;
        more = found.next !== null;
      }
      return { posts, more, tags, preview };
    }),
  );
