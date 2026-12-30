// A library's site grown large, for the page tree's stories and tests: a few hundred pages in four levels, a section of
// 63 pages and one of 2 140, with edits, pages that aren't on the site, a members' page and long titles among them.
// sites.tree is answered as the core answers it: a level a page at a time with a cursor, and a page on its own; and so is
// entries.find under a page, with a text, a status and a sort.
import type { Answer, Call, Handler, Json } from "./fakeHost.js";
import { changesets, libraryHost, node, notInTree, type LibraryOptions } from "./fixtures.js";

type Page = { [key: string]: Json };

const idOf = (n: number) => `0195f3b0-0000-7000-8000-0000001${n.toString(16).padStart(5, "0")}`;

const SECTIONS: readonly (readonly [string, readonly (readonly [string, readonly string[]])[]])[] = [
  ["Visit us", [["Opening hours", []], ["Branches", ["Main library", "Harbour branch", "Hillside branch", "The book bus"]], ["Getting here", ["By bus and tram", "Parking", "Step-free access and wheelchair loans at every branch"]], ["Rooms to book", ["Study rooms", "Meeting rooms", "The recording studio"]]]],
  ["Borrow and read", [["Become a member", ["Children", "Students", "Visitors"]], ["E-books and audiobooks", ["On a phone", "On an e-reader"]], ["Loans and renewals", []], ["Request a book we don't have from another library in the country", []]]],
  ["What's on", [["Talks", ["Garden talk in April", "An evening about maps"]], ["Courses", ["Beginner's bookbinding", "Family history"]], ["For children", ["Story time", "Coding club", "Summer reading"]]]],
  ["For schools", [["Class visits", []], ["Book boxes", []], ["Reading weeks", ["Year 3", "Year 5", "Year 7"]]]],
  ["Collections", [["Local history", ["Photographs", "Newspapers", "Maps and drawings"]], ["Music", []], ["Manuscripts", []]]],
];

export interface BigSite {
  home: string;
  /** Pages by title. */
  ids: { readonly [title: string]: string };
  count: number;
  level: (parent: string | null, changeset: string | null) => Page[];
  find: (id: string, changeset: string | null) => Page | undefined;
}

function build(): BigSite {
  let next = 1;
  const ids: { [title: string]: string } = {};
  const children = new Map<string | null, Page[]>();
  const add = (title: string, parent: string | null, extra: Page = {}): string => {
    const id = idOf(next++);
    ids[title] ??= id;
    const list = children.get(parent) ?? [];
    list.push({ ...(node(id, "landingPage", title, 0, parent, "published", "published") as Page), ...extra });
    children.set(parent, list);
    return id;
  };
  const home = add("Home", null);
  for (const [section, pages] of SECTIONS) {
    const at = add(section, home);
    for (const [title, under] of pages) {
      const page = add(title, at);
      for (const name of under) add(name, page);
    }
  }
  const news = add("News", home, { type: "newsList" });
  for (let i = 1; i <= 63; i++) add(`News story ${i}`, news, { type: "newsStory" });
  const catalogue = add("Reading lists", home);
  for (let i = 1; i <= 2140; i++) add(`Reading list ${i}`, catalogue);
  const about = add("About the library", home);
  for (const name of ["Staff", "Board members", "Annual reports", "Jobs", "Press"]) add(name, about);
  const edited = new Set(["Opening hours", "Harbour branch", "News story 2", "News story 47", "Reading list 45", "Jobs"].map((t) => ids[t]));
  const inApril = new Set(["What's on", "Garden talk in April", "News story 1"].map((t) => ids[t]));
  const off = new Set(["Coding club", "Annual reports"].map((t) => ids[t]));
  const members = ids["Board members"];
  const level = (parent: string | null, changeset: string | null) =>
    (children.get(parent) ?? []).map((page): Page => {
      const id = String(page["id"]);
      const changed = changeset === null ? edited.has(id) : changeset === changesets.april && inApril.has(id);
      const status = off.has(id) ? "unpublished" : changed ? "changed" : "published";
      return {
        ...page,
        status,
        statuses: [{ locale: "en", status }, { locale: "nb", status: off.has(id) ? "unpublished" : "published" }],
        hasChildren: children.has(id),
        ...(off.has(id) && changeset !== null ? { layer: "shared" } : {}),
        ...(id === members ? { effectiveVisibility: [["members"]], visibility: ["members"] } : {}),
      };
    });
  const find = (id: string, changeset: string | null) => {
    for (const [parent, pages] of children) if (pages.some((p) => p["id"] === id)) return level(parent, changeset).find((p) => p["id"] === id);
    return undefined;
  };
  return { home, ids, count: next - 1, level, find };
}

export const bigSite = build();

/** sites.tree over the large site. */
export function bigTree(call: Call): Answer {
  const q = new URL(call.path, "https://cms.example.com").searchParams;
  const layer = q.get("changeset");
  const root = q.get("root");
  const itself = root === null ? null : bigSite.find(root, layer);
  if (itself === undefined) return notInTree;
  const counted = q.get("count") === "true" ? { childCount: { count: bigSite.level(root, layer).length, more: false } } : {};
  const answer = (items: Page[], next: string | null): Answer => ({ status: 200, body: { site: "main", changeset: layer, items, next, ...counted } });
  if (itself && q.get("depth") === "0") return answer([{ ...itself, depth: 0 }], null);
  const all = bigSite.level(root, layer);
  const from = Number(q.get("cursor") ?? "0");
  const limit = Number(q.get("limit") ?? "50");
  const page = all.slice(from, from + limit).map((n) => ({ ...n, depth: root === null ? 0 : 1 }));
  return answer([...(itself && from === 0 ? [{ ...itself, depth: 0 }] : []), ...page], from + limit < all.length ? String(from + limit) : null);
}

/** entries.find with a parent, over the large site. */
export function bigFind(call: Call): Answer {
  const q = new URL(call.path, "https://cms.example.com").searchParams;
  const text = (q.get("q") ?? "").toLowerCase();
  const status = q.get("status") === "draft" ? "unpublished" : q.get("status");
  const types = q.getAll("type");
  const found = bigSite
    .level(q.get("parent"), q.get("changeset"))
    .filter((p) => String(p["title"]).toLowerCase().includes(text) && (status === null || p["status"] === status) && (types.length === 0 || types.includes(String(p["type"]))));
  const sort = q.get("sort") ?? "";
  if (sort.endsWith("title")) found.sort((a, b) => String(a["title"]).localeCompare(String(b["title"]), "en", { numeric: true }));
  if (sort === "-title") found.reverse();
  const from = Number(q.get("cursor") ?? "0");
  const limit = Number(q.get("limit") ?? "20");
  const items = found.slice(from, from + limit).map((p) => ({ ...p, locale: "en", locales: ["en", "nb"], updatedAt: "2026-11-28T10:00:00Z" }));
  return { status: 200, body: { items, next: from + limit < found.length ? String(from + limit) : null } };
}

/** The library with the large tree. */
export function bigSiteHost(options: LibraryOptions = {}): Handler {
  const library = libraryHost(options);
  return (call) => {
    const url = new URL(call.path, "https://cms.example.com");
    if (url.pathname === "/api/authoring/v1/sites/main/tree") return bigTree(call);
    return call.method === "GET" && url.pathname === "/api/authoring/v1/entries" && url.searchParams.has("parent") ? bigFind(call) : library(call);
  };
}
