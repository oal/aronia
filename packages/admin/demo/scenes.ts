// The demonstration opened at one part of the admin, for the website's docs: `index.html?scene=media` and so on. A scene
// is a world and a path. The journal is the start page's demonstration (demo/host.ts, with its working preview); the
// library is the stories' content (testing/fixtures.ts), which covers every section, and has no preview pane. Opened
// with a scene the demonstration hides its switch. scripts/admin-demo-shots.mjs captures the docs' screenshots from these.
import type { Answer, Call, Handler, Json } from "../testing/fakeHost.js";
import { accessOf } from "../testing/fakeHost.js";
import { assetHost, assetIds, changesetHost, changesets, editorHost, ids, libraryHost, peopleHost, systemHost } from "../testing/fixtures.js";
import { editorPath } from "./DemoSwitch.js";

const BASE = "/api/authoring/v1";

export type World = "journal" | "library";
export interface Scene {
  world: World;
  /** The admin path it opens at, after /admin. */
  path: string;
}

const library = (path: string): Scene => ({ world: "library", path });

export const scenes = {
  home: library("/"),
  tree: library("/content"),
  editor: { world: "journal", path: editorPath },
  changesets: library("/changesets"),
  review: library(`/changesets/${changesets.newsletter}`),
  media: library("/assets"),
  "media-list": library("/assets?view=list"),
  asset: library(`/entries/${assetIds.blossom}`),
  people: library("/people"),
  handlers: library("/system/handlers"),
  webhooks: library("/system/webhooks"),
  jobs: library("/system/jobs"),
} satisfies { [name: string]: Scene };

export type SceneName = keyof typeof scenes;

/** The scene the address names (`?scene=`), or null for the start page's demonstration. */
export function sceneOf(search: string): Scene | null {
  const name = new URLSearchParams(search).get("scene");
  return name !== null && Object.hasOwn(scenes, name) ? scenes[name as SceneName] : null;
}

/** One host over every fixture: each call goes to the fixture host that owns its path; access is all of theirs. */
export function libraryWorld(): Handler {
  const tree = libraryHost();
  const editor = editorHost();
  const assets = assetHost();
  const people = peopleHost();
  const system = systemHost();
  const review = changesetHost(changesets.newsletter);
  const assetIdSet = new Set<string>(Object.values(assetIds));

  const ops = new Set<string>();
  const permissions = new Set<string>();
  const ask: Call = { method: "GET", path: `${BASE}/access`, body: null, authorization: null, idempotencyKey: null, file: null, confirmToken: null };
  for (const host of [tree, editor, assets, people, system, review]) {
    const answer = host(ask) as { body: { operations: string[]; permissions: string[] } } | undefined;
    answer?.body.operations.forEach((o) => ops.add(o));
    answer?.body.permissions.forEach((p) => permissions.add(p));
  }
  const access = accessOf({ operations: [...ops], permissions: [...permissions], approve: true });

  return (call: Call): Answer | Promise<Answer> => {
    const url = new URL(call.path, "https://library.example.com");
    const path = url.pathname.slice(BASE.length);
    const id = path.split("/")[2] ?? "";
    if (path === "/access") return { status: 200, body: access as Json };
    if (path === "/schema" || path.startsWith("/uploads")) return assets(call);
    if (path.startsWith("/users") || path.startsWith("/roles")) return people(call);
    if (/^\/(webhooks|jobs|handlers|events\/types)/.test(path)) return system(call);
    if (path.startsWith("/entries/") && assetIdSet.has(id)) return assets(call);
    if (path.startsWith("/entries/") && id === ids.gardenTalk) return editor(call);
    if (path === "/entries" && call.method === "GET" && url.searchParams.getAll("type").some((t) => t === "image" || t === "document")) return assets(call);
    if (path.startsWith("/changesets")) return review(call);
    return tree(call);
  };
}
