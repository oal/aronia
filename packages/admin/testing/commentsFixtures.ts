// The library's comments (docs/spec/15-comments.md) for the stories: open ones on two pages, one an agent couldn't fix, one fixed in a
// request, one whose text has changed. Never imported by the app.
import { commentOf, commentOperations, commentsHost, readComments, replyOf, type FakeComment } from "./commentsHost.js";
import type { Handler, Json } from "./fakeHost.js";
import { ago, changesets, ids, people } from "./fixtures.js";

const at = (id: string, title: string): FakeComment["entry"] => ({ id, type: "newsStory", site: "main", title, address: null, changeset: null });
const hours = at(ids.springHours, "Spring opening hours");
const garden = at(ids.gardenTalk, "Garden talk in April");

export const libraryComments = {
  open: commentOf(1, hours, "Sundays are 12 to 16 from April.", people.nora, ago(60 * 26), { anchor: { locale: "en", path: "summary", quote: "open every day from 10 to 18" } }),
  answered: commentOf(2, hours, "The café is closed until June. Can we suggest the restaurant instead?", people.kari, ago(60 * 48), {
    anchor: { locale: "en", path: "body", quote: "the café on the first floor" },
    replies: [replyOf(1, "Yes, the restaurant is open all year.", people.ola, ago(180))],
  }),
  changed: commentOf(3, hours, "A bit flat. Can it mention the reading room?", people.ola, ago(60 * 24 * 5), { anchor: { locale: "en", path: "title", quote: "New hours" }, textChanged: true }),
  fixed: commentOf(4, garden, "People ask what to bring. Say it here.", people.ola, ago(60 * 20), {
    anchor: { locale: "en", path: "body", quote: "Bring good shoes" },
    fixedIn: { changeset: changesets.claude, title: "Comment fixes", state: "open", owner: people.claude, by: people.claude, agent: true, at: ago(42) },
    replies: [replyOf(2, "Added a sentence about shoes and rain.", people.claude, ago(42), true)],
  }),
  needsYou: commentOf(5, garden, "Link to the packing list.", people.nora, ago(60 * 24 * 4), { replies: [replyOf(3, "There is no packing list on the site. Which page do you mean?", people.claude, ago(40), true)] }),
  resolved: commentOf(6, hours, "Name the bus stop.", people.nora, ago(60 * 24 * 6), { state: "resolved", resolvedBy: people.ola, resolvedAt: ago(60) }),
} as const;

/** `base` with these comments; `may: "read"` is a person who reads them and can't write. */
export function withComments(base: Handler, { comments = Object.values(libraryComments), may = "write", answer }: { comments?: readonly FakeComment[]; may?: "read" | "write"; answer?: Handler } = {}): Handler {
  const host = commentsHost(comments, { me: people.ola });
  return async (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path.startsWith("/api/authoring/v1/comments")) return (await answer?.(call)) ?? host.handler(call);
    const given = await base(call);
    if (path !== "/api/authoring/v1/access" || given === undefined || !("body" in given)) return given;
    const access = given.body as { [key: string]: Json };
    return { ...given, body: { ...access, operations: [...(access["operations"] as string[]), ...(may === "read" ? readComments : commentOperations)] } };
  };
}
