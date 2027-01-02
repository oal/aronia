// Comments on the fake host (docs/spec/15-comments.md), kept in memory: what the tests, the stories and the demonstration read, answer
// and resolve. Never imported by the app.
import type { Actor as DemoActor } from "../demo/content.js";
import type { Answer, Call, Json } from "./fakeHost.js";

const BASE = "/api/authoring/v1";

export type Who = Pick<DemoActor, "kind" | "id" | "client" | "name">;

/** The operations on comments, for access.mine; a person who may only read has the first. */
export const readComments = ["comments.list"];
export const commentOperations = [...readComments, "comments.create", "comments.delete", "comments.markFixed", "comments.reopen", "comments.reply", "comments.resolve"];

export interface FakeReply {
  id: string;
  body: string;
  author: Who;
  agent: boolean;
  createdAt: string;
}

export interface FakeComment {
  id: string;
  entry: { id: string; type: string; site: string | null; title: string | null; address: string | null; changeset: string | null };
  anchor: { locale: string | null; path: string | null; quote: string | null; before: string | null; after: string | null };
  body: string;
  author: Who;
  agent: boolean;
  createdAt: string;
  state: "open" | "resolved";
  textChanged?: boolean | null;
  fixedIn?: { changeset: string | null; title: string | null; state: string | null; owner: Who | null; by: Who; agent: boolean; at: string } | null;
  resolvedBy?: Who | null;
  resolvedAt?: string | null;
  replies?: FakeReply[];
}

const idOf = (n: number) => `0195f3c0-0000-7000-8000-${n.toString(16).padStart(12, "0")}`;

/** A comment with what most of them have; `n` makes its id. */
export function commentOf(n: number, entry: FakeComment["entry"], body: string, author: Who, createdAt: string, more: Partial<Omit<FakeComment, "anchor">> & { anchor?: Partial<FakeComment["anchor"]> } = {}): FakeComment {
  const { anchor, ...rest } = more;
  return { id: idOf(n), entry, body, author, agent: false, createdAt, state: "open", replies: [], ...rest, anchor: { locale: null, path: null, quote: null, before: null, after: null, ...anchor } };
}

export const replyOf = (n: number, body: string, author: Who, createdAt: string, agent = false): FakeReply => ({ id: idOf(0x1000 + n), body, author, agent, createdAt });

export interface CommentsOptions {
  me: Who;
  /** What a new comment says of its entry. */
  entryOf?: (id: string) => FakeComment["entry"];
  /** Comments whose text isn't there any more, as the host sees it now (told the changeset the text is compared with). */
  changed?: (comment: FakeComment, changeset: string | null) => boolean;
  /** Comments a page of the list has, in place of the limit asked for. */
  pageSize?: number;
  /** The person manages users, and may delete anybody's. */
  manages?: boolean;
}

export function commentsHost(seed: readonly FakeComment[], { me, entryOf, changed, pageSize, manages = false }: CommentsOptions) {
  let comments: FakeComment[] = seed.map((c) => ({ ...c, replies: [...(c.replies ?? [])] }));
  let made = 0x500;
  const mine = (who: Who) => manages || (who.id === me.id && who.client === me.client);
  const view = (c: FakeComment, changeset: string | null): Json =>
    ({
      ...c,
      textChanged: c.textChanged === null ? null : c.state === "open" && (c.textChanged === true || (changed?.(c, changeset) ?? false)),
      mayDelete: mine(c.author),
      replies: (c.replies ?? []).map((r) => ({ ...r, mayDelete: mine(r.author) })),
    }) as unknown as Json;
  const missing: Answer = { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "comment", detail: "No comment has that id.", hint: "" } };

  const handler = (call: Call): Answer => {
    const url = new URL(call.path, "https://cms.example.com");
    if (!url.pathname.startsWith(`${BASE}/comments`)) return undefined;
    const [id, action] = url.pathname.slice(`${BASE}/comments`.length).split("/").filter(Boolean);
    const body = (call.body ?? {}) as { [key: string]: Json };
    const now = new Date().toISOString();
    if (id === "list" && action === undefined && call.method === "POST") {
      const text = (key: string) => (typeof body[key] === "string" ? body[key] : null);
      const list = (key: string) => (Array.isArray(body[key]) ? body[key] : null);
      const state = text("state") ?? "open";
      const [ids, entries, site] = [list("ids"), list("entries"), text("site")];
      const all = comments.filter((c) => (state === "all" || c.state === state) && (ids === null || ids.includes(c.id)) && (entries === null || entries.includes(c.entry.id)) && (site === null || c.entry.site === null || c.entry.site === site));
      // An entry's together, as the host gives them.
      const order = [...new Set(all.map((c) => c.entry.id))];
      all.sort((a, b) => order.indexOf(a.entry.id) - order.indexOf(b.entry.id));
      const from = Number(text("cursor") ?? 0);
      const to = from + (Math.min(pageSize ?? Infinity, Number(body["limit"] ?? 50)));
      return { status: 200, body: { items: all.slice(from, to).map((c) => view(c, text("changeset"))), total: all.length, next: to < all.length ? String(to) : null } };
    }
    if (id === undefined) {
      const of = String(body["entry"]);
      const text = (key: string) => (typeof body[key] === "string" ? body[key] : null);
      const comment = commentOf(++made, comments.find((c) => c.entry.id === of)?.entry ?? entryOf?.(of) ?? { id: of, type: "article", site: null, title: null, address: null, changeset: null }, String(body["body"]), me, now, {
        anchor: { locale: text("locale"), path: text("path"), quote: text("quote"), before: text("before"), after: text("after") },
      });
      comments.push(comment);
      return { status: 201, body: view(comment, text("changeset")) };
    }
    const comment = comments.find((c) => c.id === id);
    if (!comment) return missing;
    const answer = () => ({ status: 200, body: view(comment, null) });
    const say = (text: Json | undefined) => void (typeof text === "string" && comment.replies!.push(replyOf(++made, text, me, now)));
    if (action === "replies") {
      say(body["body"]);
      return answer();
    }
    if (action === "resolve") {
      Object.assign(comment, { state: "resolved", resolvedBy: me, resolvedAt: now, fixedIn: null });
      return answer();
    }
    if (action === "reopen") {
      Object.assign(comment, { state: "open", resolvedBy: null, resolvedAt: null, fixedIn: null });
      return answer();
    }
    if (action === "delete") {
      const reply = typeof body["reply"] === "string" ? body["reply"] : null;
      if (reply === null) comments = comments.filter((c) => c !== comment);
      else comment.replies = comment.replies!.filter((r) => r.id !== reply);
      return { status: 200, body: { comment: id, reply } };
    }
    return undefined;
  };
  return {
    handler,
    /** Publishing a changeset resolves what is fixed in it; abandoning it opens that again. */
    settle(changeset: string, published: boolean) {
      for (const c of comments) if (c.state === "open" && c.fixedIn?.changeset === changeset) Object.assign(c, published ? { state: "resolved", resolvedBy: me, resolvedAt: new Date().toISOString() } : { fixedIn: null });
    },
  };
}
