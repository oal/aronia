// Realistic content for the page-level stories (and any test that wants it): a public library's site in English and
// Norwegian, its page tree with drafts, a lease and a deleted page, changesets in every state (an agent's among them),
// and the people who work on it. Everything answers through the shared fake host (fakeHost.tsx): `libraryHost` is a
// Handler, with options for where the tab's edits go. Never imported by the app.
import { leaseAnswer, liveOperations, presentAt } from "./live.js";
import { ADMIN_CLIENT, accessOf, hasWords, type Answer, type Call, type Handler, type Json } from "./fakeHost.js";

const BASE = "/api/authoring/v1";

/** A time `minutes` ago (relative times in the stories read as they would on a working day). */
export function ago(minutes: number): string {
  return new Date(Date.now() - minutes * 60_000).toISOString();
}

/** In `hours` from now. */
export function inHours(hours: number): string {
  return new Date(Date.now() + hours * 3_600_000).toISOString();
}

export const people = {
  ola: { kind: "user", id: "ola@example.com", client: ADMIN_CLIENT, name: "Ola Nordmann" },
  nora: { kind: "user", id: "nora@example.com", client: ADMIN_CLIENT, name: "Nora Berg" },
  kari: { kind: "user", id: "kari@example.com", client: ADMIN_CLIENT, name: "Kari Nilsen" },
  /** Claude, working for Kari: an agent is always named, by its client. */
  claude: { kind: "user", id: "kari@example.com", client: "Claude", name: "Kari Nilsen" },
} as const satisfies { [key: string]: Json };

export const ids = {
  home: "0195f3b0-0000-7000-8000-000000000001",
  about: "0195f3b0-0000-7000-8000-000000000002",
  hours: "0195f3b0-0000-7000-8000-000000000003",
  gardenTalk: "0195f3b0-0000-7000-8000-000000000004",
  volunteer: "0195f3b0-0000-7000-8000-000000000005",
  news: "0195f3b0-0000-7000-8000-000000000006",
  springHours: "0195f3b0-0000-7000-8000-000000000007",
  readingRoom: "0195f3b0-0000-7000-8000-000000000008",
  board: "0195f3b0-0000-7000-8000-000000000009",
  contact: "0195f3b0-0000-7000-8000-00000000000a",
  oldExhibition: "0195f3b0-0000-7000-8000-00000000000b",
  mainMenu: "0195f3b0-0000-7000-8000-00000000000c",
  footerMenu: "0195f3b0-0000-7000-8000-00000000000d",
  staffRoom: "0195f3b0-0000-7000-8000-00000000000e",
} as const;

export const changesets = {
  april: "0195f3b0-1a2b-7c3d-8e4f-00000000c001",
  claude: "0195f3b0-1a2b-7c3d-8e4f-00000000c002",
  newsletter: "0195f3b0-1a2b-7c3d-8e4f-00000000c003",
  summer: "0195f3b0-1a2b-7c3d-8e4f-00000000c004",
  published: "0195f3b0-1a2b-7c3d-8e4f-00000000c005",
  readingHour: "0195f3b0-1a2b-7c3d-8e4f-00000000c006",
  children: "0195f3b0-1a2b-7c3d-8e4f-00000000c007",
} as const;

const page = (key: string, label: string, extra: { [key: string]: Json } = {}): Json => ({
  key,
  kind: "page",
  name: label,
  label,
  localized: true,
  titleField: "title",
  route: { pattern: "{parent}/{slug}", tree: true },
  fields: [
    { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false, localized: true },
    { key: "title", kind: "text", label: "Title", required: true, localized: true },
  ],
  ...extra,
});

/** The library's model: pages in a tree (landing pages, events, a news list and its stories), articles, authors, tags, the site's settings, menus, images. */
export const manifest: Json = {
  types: [
    page("landingPage", "Landing page", { description: "A page with sections, for the front page and the big topics" }),
    page("eventPage", "Event", {
      description: "A talk, a course or an opening, with its time and place",
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false, localized: true },
        { key: "title", kind: "text", label: "Title", required: true, localized: true, constraints: { maxLength: 120 } },
        { key: "summary", kind: "text", label: "Summary", description: "One or two sentences for lists and search results.", multiLine: true, nullable: true, localized: true, constraints: { maxLength: 300 } },
        { key: "image", kind: "asset", targets: ["image"], label: "Image", nullable: true },
        { key: "body", kind: "richText", label: "Text", localized: true, components: ["quote"] },
        { key: "starts", kind: "instant", label: "Starts", required: true, group: "When and where" },
        { key: "place", kind: "text", label: "Place", nullable: true, group: "When and where", localized: true },
        { key: "speaker", kind: "ref", targets: ["author"], label: "Speaker", nullable: true, group: "When and where" },
        { key: "seats", kind: "number", label: "Seats", nullable: true, group: "Sign-up", constraints: { min: 1, max: 200 } },
        { key: "signUp", kind: "link", label: "Sign-up link", nullable: true, group: "Sign-up", visibility: ["members"] },
      ],
    }),
    page("newsList", "News list", { childTypes: ["newsStory"] }),
    page("newsStory", "News story", { parentTypes: ["newsList"], leaf: true }),
    { key: "article", kind: "entry", name: "Article", label: "Article", localized: true, titleField: "title", fields: [{ key: "title", kind: "text", label: "Title", required: true, localized: true }] },
    { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
    { key: "tag", kind: "entry", name: "Tag", label: "Tag", localized: true, titleField: "label", fields: [{ key: "label", kind: "text", label: "Label", required: true, localized: true }] },
    { key: "siteSettings", kind: "entry", name: "Site settings", label: "Site settings", singleton: true, fields: [{ key: "name", kind: "text", label: "Name" }] },
    { key: "menu", kind: "entry", name: "Menu", label: "Menu", singleton: true, singletonKey: "key", localized: true, titleField: "key", fields: [{ key: "key", kind: "text", label: "Key", required: true, localized: true }] },
    { key: "image", kind: "asset", name: "Image", label: "Image", assetKind: "image", titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alt text" }, { key: "decorative", kind: "boolean", label: "Decorative" }] },
    { key: "hero", kind: "component", name: "Hero", label: "Hero", fields: [] },
    { key: "quote", kind: "component", name: "Quote", label: "Quote", titleField: "text", fields: [{ key: "text", kind: "text", label: "Quotation", multiLine: true }, { key: "by", kind: "text", label: "Said by", nullable: true }] },
  ],
  objects: [],
  enums: [],
  visibilityGroups: [
    { key: "members", label: "Members", description: "Readers with a library card" },
    { key: "staff", label: "Staff", description: "The library's own people" },
  ],
  labels: {
    nb: {
      "visibility:members": "Medlemmer",
      "visibility:members:description": "Lesere med lånekort",
      "visibility:staff": "Ansatte",
      "visibility:staff:description": "Bibliotekets egne folk",
      landingPage: "Landingsside",
      eventPage: "Arrangement",
      newsList: "Nyhetsliste",
      newsStory: "Nyhetssak",
      article: "Artikkel",
      author: "Forfatter",
      tag: "Stikkord",
      siteSettings: "Nettstedsinnstillinger",
      menu: "Meny",
      image: "Bilde",
      quote: "Sitat",
      "eventPage.title": "Tittel",
      "eventPage.summary": "Ingress",
      "eventPage.summary:description": "En setning eller to til lister og søkeresultater.",
      "eventPage.image": "Bilde",
      "eventPage.body": "Tekst",
      "eventPage.starts": "Starter",
      "eventPage.place": "Sted",
      "eventPage.speaker": "Foredragsholder",
      "eventPage.seats": "Plasser",
      "eventPage.signUp": "Påmeldingslenke",
      "image.decorative": "Dekorativt bilde",
      "group:When and where": "Tid og sted",
      "group:Sign-up": "Påmelding",
    },
  },
};

type Status = "unpublished" | "published" | "changed";

/** A page as sites.tree has it; `en`/`nb` are each locale's status (null: no variant). */
export function node(id: string, type: string, title: string, depth: number, parent: string | null, en: Status, nb: Status | null, extra: { [key: string]: Json } = {}): { [key: string]: Json } {
  const statuses: Json[] = [{ locale: "en", status: en }, ...(nb ? [{ locale: "nb", status: nb }] : [])];
  return {
    id,
    type,
    locale: "en",
    title,
    status: en,
    statuses,
    locales: nb ? ["en", "nb"] : ["en"],
    parent,
    url: null,
    updatedAt: ago(90),
    depth,
    hasChildren: false,
    moved: false,
    leases: [],
    ...extra,
  };
}

/** The events site's root page (with two sites). */
export const eventsRoot = "0195f3b0-0000-7000-8000-0000000e0001";

/** Nora has Opening hours open in a form. */
const noraLease: Json = { locale: "en", layer: null, field: null, actor: { kind: "user", id: people.nora.id, client: ADMIN_CLIENT }, name: people.nora.name, since: ago(4), expiresAt: inHours(0.1) };
/** Claude has About us open in its changeset. */
const claudeLease: Json = { locale: "nb", layer: changesets.claude, field: null, actor: { kind: "user", id: people.kari.id, client: "Claude" }, name: people.kari.name, since: ago(2), expiresAt: inHours(0.1) };

/** The site's pages: Home at the top with its pages under it, and News with its stories. */
export function treeLevel(root: string | null, changeset: string | null): Json[] {
  const inApril = changeset === changesets.april;
  if (root === null) return [node(ids.home, "landingPage", "Home", 0, null, "published", "published", { hasChildren: true })];
  if (root === ids.home)
    return [
      node(ids.about, "landingPage", "About us", 1, ids.home, "published", "published", { leases: [claudeLease] }),
      node(ids.hours, "landingPage", "Opening hours", 1, ids.home, "published", "published", { leases: [noraLease] }),
      node(ids.gardenTalk, "eventPage", "Garden talk in April", 1, ids.home, inApril ? "changed" : "published", "published"),
      node(ids.volunteer, "landingPage", "Volunteer with us", 1, ids.home, "changed", "published"),
      node(ids.news, "newsList", "News", 1, ids.home, "published", "published", { hasChildren: true }),
      node(ids.board, "landingPage", "Board members", 1, ids.home, "unpublished", null, { moved: inApril, ...(inApril ? { visibilityChanged: true } : { effectiveVisibility: [["members"]], visibility: ["members"] }) }),
      node(ids.contact, "landingPage", "Contact", 1, ids.home, "published", "changed"),
      node(ids.staffRoom, "landingPage", "Staff room", 1, ids.home, "published", null, { effectiveVisibility: [["staff"]], visibility: ["staff"] }),
    ];
  if (root === ids.news)
    return [
      ...(inApril ? [node(ids.springHours, "newsStory", "Spring opening hours", 1, ids.news, "unpublished", null)] : []),
      node(ids.readingRoom, "newsStory", "New reading room opens", 1, ids.news, "published", "published"),
    ];
  return [];
}

/** The page itself, as sites.tree answers a walk of depth 0 from it (null: not a page of the library's tree). */
export function treePage(id: string, changeset: string | null): Json | null {
  return [null, ids.home, ids.news].flatMap((parent) => treeLevel(parent, changeset)).find((n) => (n as { id: string }).id === id) ?? null;
}

/** sites.tree's 404 for an entry that isn't in the site's tree. */
export const notInTree: Answer = { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "entry" } };

function changeset(id: string, title: string, owner: Json, state: string, extra: { [key: string]: Json } = {}): { [key: string]: Json } {
  return {
    id,
    title,
    description: null,
    kind: "named",
    state,
    owner,
    publishAt: null,
    version: 3,
    contentHash: "c0ffee",
    createdAt: ago(60 * 24 * 3),
    updatedAt: ago(35),
    publishedAt: null,
    reviewRequestedAt: null,
    authors: [{ ...(owner as { [key: string]: Json }), agent: false, firstAt: ago(60 * 24 * 3) }],
    entries: [],
    sites: ["main"],
    ...extra,
  };
}

/** Every changeset the stories know, by id. */
export const changesetRecords: { [id: string]: { [key: string]: Json } } = {
  [changesets.april]: changeset(changesets.april, "April program", people.ola, "open", { description: "The talks and courses for April, and the spring opening hours.", sites: ["events", "main"] }),
  [changesets.claude]: changeset(changesets.claude, "", people.claude, "open", { kind: "agent", authors: [{ ...people.claude, agent: true, firstAt: ago(40) }] }),
  [changesets.newsletter]: changeset(changesets.newsletter, "Autumn newsletter", people.nora, "in_review", { reviewRequestedAt: ago(50) }),
  [changesets.summer]: changeset(changesets.summer, "Summer reading", people.ola, "scheduled", { publishAt: inHours(50), sites: ["events"] }),
  [changesets.published]: changeset(changesets.published, "Holiday closing", people.kari, "published", { publishedAt: ago(20) }),
};

/** What Ola asked others to look at (`withEditor`): one nobody has looked at yet, and one Nora sent back. */
const withEditor: typeof changesetRecords = {
  [changesets.readingHour]: changeset(changesets.readingHour, "Reading hour for families", people.ola, "in_review", { reviewRequestedAt: ago(180) }),
  [changesets.children]: changeset(changesets.children, "The children's corner", people.ola, "open", { reviewRequestedAt: ago(60 * 26) }),
};

/** Who can approve what Ola asks about, as changesets.get and entries.approvers answer: Nora and Kari, or Ola. */
export const approvers = { names: ["Kari Nilsen", "Nora Berg"], count: 2, you: true };

/** What changesets.get says beyond the list of one that was asked about: who asked, what came back, and how many entries. */
function reviewed(record: { [key: string]: Json }): { [key: string]: Json } {
  if (!record["reviewRequestedAt"]) return record;
  const step = (by: Json, at: Json, comment: string | null): Json => ({ by, at, contentHash: "h", comment });
  return {
    ...record,
    entries: [ids.hours, ids.springHours, ids.contact].map((id) => ({ id, type: "landingPage", title: "Opening hours", created: false, parts: [{ locale: "en", revision: 2, changedFields: ["title"], conflicts: [] }], changes: [] })),
    review: {
      requested: step(record["owner"]!, record["reviewRequestedAt"]!, null),
      approvals: [],
      rejected: record["id"] === changesets.children ? step(people.nora, ago(90), "Say which days the corner is staffed, then it is ready.") : null,
      approved: false,
      approvalStale: false,
      approvalPath: `/admin/changesets/${record["id"] as string}`,
      history: [],
      authors: [],
      approvers,
    },
  };
}

/** The entries Ola edited last (Today's Carry on writing has those with edits that aren't published). */
function recent(changeset: string | null): Json[] {
  const entry = (id: string, type: string, title: string, status: Status, minutes: number, site: string | null = "main"): Json => ({
    id,
    type,
    locale: "en",
    title,
    status,
    site,
    url: null,
    locales: ["en", "nb"],
    parent: ids.home,
    updatedAt: ago(minutes),
    statuses: [{ locale: "en", status }],
    lastEdit: { at: ago(minutes), by: people.ola },
    hasDraftChanges: status !== "published",
    leases: [],
  });
  return [
    entry(ids.gardenTalk, "eventPage", "Garden talk in April", changeset ? "changed" : "published", 12),
    entry(ids.volunteer, "landingPage", "Volunteer with us", "changed", 45),
    entry(ids.board, "landingPage", "Board members", "unpublished", 60 * 5),
    entry("0195f3b0-0000-7000-8000-0000000000a1", "article", "Five books for a rainy weekend", "published", 60 * 26),
    entry("0195f3b0-0000-7000-8000-0000000000a2", "author", "Ingrid Berg", "published", 60 * 49, null),
  ];
}

/** A type's list (articles, or anything else: the same few, typed as asked). */
export function typeList(type: string): Json[] {
  const titles: { [type: string]: [string, Status, Status | null][] } = {
    article: [
      ["Five books for a rainy weekend", "published", "published"],
      ["How to borrow e-books", "changed", "published"],
      ["Reading circles for beginners", "unpublished", null],
      ["Our favorite picture books", "published", "changed"],
    ],
    author: [
      ["Ingrid Berg", "published", null],
      ["Per Hansen", "changed", null],
    ],
    image: [
      ["Snow on a mountain ridge under moving clouds", "published", null],
      ["Flour-dusted loaves in a basket", "published", null],
      ["Garlic bulbs and rosemary in a metal bowl", "changed", null],
    ],
  };
  const rows = titles[type] ?? [["Garden talk in April", "published", "published"]];
  // The type in the id's last digits, so two types' lists don't share ids in the demonstration.
  const typeBase = 0x1000 + ([...type].reduce((sum, ch) => sum + ch.charCodeAt(0), 0) % 0x600) * 0x10;
  return rows.map(([title, en, nb], i) => ({
    id: `0195f3b0-0000-7000-8000-${(typeBase + i).toString(16).padStart(12, "0")}`,
    type,
    locale: "en",
    title,
    status: en,
    site: "main",
    url: null,
    locales: nb ? ["en", "nb"] : ["en"],
    parent: null,
    updatedAt: ago(30 + i * 200),
    statuses: [{ locale: "en", status: en }, ...(nb ? [{ locale: "nb", status: nb }] : [])],
    lastEdit: { at: ago(30 + i * 200), by: [people.ola, people.nora, people.kari, people.claude][i % 4]! },
    leases: i === 1 ? [noraLease] : [],
  }));
}

export interface LibraryOptions {
  /** A page that should be off the site by now, and isn't: a live page under it. */
  stillLive?: boolean;
  /**
   * The second site (events.example.org, without a preview address) beside the library's: the site switcher shows, and
   * Ola reads both, so the tab starts on All sites.
   */
  twoSites?: boolean;
  /** With two sites, Ola reads the library's only (a grant limited to it): the tab starts on the library. */
  oneSiteAccess?: boolean;
  /** The second site has no origin configured (Settings → Sites warns). */
  noEventsOrigin?: boolean;
  /** A third site (the journal) with each locale on its own host, nb's origin missing (Settings → Sites warns). */
  hostPerLocale?: boolean;
  /** Ola may approve (Today's Waiting for you). Default true. */
  approve?: boolean;
  /** Changesets Ola asked others to look at (Today's With an editor). */
  withEditor?: boolean;
  /** Nothing in any list (Today's first day). */
  empty?: boolean;
  /** With two sites, the events site has no pages yet (Content's overview says it has no root page). */
  eventsWithoutRoot?: boolean;
  /** No changeset is in review (Content's overview: nothing waiting on any site). */
  nothingInReview?: boolean;
  /** With two sites, a third: City Museum (two words, so two letters in its mark), with its root page. */
  museum?: boolean;
  /** Ola's grant is limited (M21-B): to a page's subtree, to a type or to a site. The tree says, per page, what he may change there. */
  limitedTo?: LimitedTo;
  /** Ola may make preview tokens (Today's Compare, with a preview site). */
  previews?: boolean;
}

const everyRight = ["content.write", "content.publish", "content.delete"];

/**
 * access.mine's `unsited` for the library's model, as the core lists it: the types whose entries may belong to no site
 * (not a page, singleton or redirect, and without `[AllowedIn]`).
 */
export const unsitedTypes = ["article", "author", "tag", "image"];
const unsited: Json = unsitedTypes.map((type) => ({ type, permissions: ["content.read", ...everyRight], publishDirectly: true, publishApproval: null, readOnlyFields: [] }));

/** What a grant is limited to: a page and what is under it, one type, or one site. */
export type LimitedTo = string | { type: string } | { site: string };

/**
 * access.mine for a person whose one grant is limited, as the core answers it: what they may do with every entry of a type, and where
 * they may make a new one (`create`). Reading is narrowed by a site alone.
 */
function limitedAccess(to: LimitedTo, served: readonly string[]): { [key: string]: Json } {
  const types = (manifest as { types: { key: string; kind: string; route?: { tree?: boolean } | null }[] }).types.filter((t) => t.kind !== "component");
  const everything = ["content.read", ...everyRight];
  const row = (type: (typeof types)[number], site: string | null): Json => {
    const whole = typeof to !== "string" && ("type" in to ? to.type === type.key : to.site === site);
    const under = typeof to === "string" && site === "main" && type.kind === "page" ? [to] : [];
    return {
      type: type.key,
      permissions: whole ? everything : [],
      publishDirectly: true,
      publishApproval: null,
      readOnlyFields: [],
      limited: typeof to === "string" ? [{ permissions: everything, subtree: to, locales: null, ownOnly: false }] : [],
      create: { anywhere: whole, under },
    };
  };
  const reads = typeof to !== "string" && "site" in to ? [to.site] : served;
  return accessOf({
    operations,
    approve: false,
    permissions: everything,
    sites: reads.map((site) => ({ site, types: types.map((type) => row(type, site)) })),
    unsited: types.filter((t) => unsitedTypes.includes(t.key)).map((type) => row(type, null)),
  });
}

const operations = [
  "live.stream",
  "presence.list",
  "access.mine",
  "schema.get",
  "sites.list",
  "sites.tree",
  "entries.find",
  "entries.search",
  "entries.get",
  "entries.create",
  "entries.update",
  "entries.move",
  "entries.unpublish",
  "entries.setPublishUntil",
  "entries.delete",
  "entries.restore",
  "entries.duplicate",
  "entries.singleton",
  "changesets.list",
  "changesets.get",
  "changesets.create",
  "changesets.addEntry",
  "changesets.approve",
];

const ok = (body: Json): Answer => ({ status: 200, body });

/**
 * A favicon for the library's site (a book on its own colour), as a data URL: a story or test gives it by origin
 * (`favicons: { [libraryOrigin]: libraryFavicon }`), so nothing is fetched.
 */
export const libraryFavicon =
  "data:image/svg+xml," +
  encodeURIComponent(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><rect width="32" height="32" rx="7" fill="#c2410c"/><path d="M8 9.5c2.6-1 5.3-.9 8 .8v13c-2.7-1.6-5.4-1.8-8-.8z" fill="#fff"/><path d="M24 9.5c-2.6-1-5.3-.9-8 .8v13c2.7-1.6 5.4-1.8 8-.8z" fill="#fde7d8"/></svg>',
  );

/** A favicon that doesn't load (not an image), as a data URL: the site keeps its letters. */
export const brokenFavicon = "data:image/png;base64,bm90IGFuIGltYWdl";

/** The library's origin (sites.list's `origin` for `main`). */
export const libraryOrigin = "https://library.example.com";

/** What `stillLive` lists. */
const stillLive: Json = {
  id: ids.oldExhibition, type: "landingPage", locale: "en", title: "Winter exhibition", status: "published", site: "main", url: "/winter-exhibition", locales: ["en"], parent: ids.home, updatedAt: ago(60 * 30), publishUntil: ago(90),
  publishUntilFailed: {
    title: "The page still has live children", status: 422, code: "validation", reason: "liveChildren", detail: "1 published page(s) sit under it.",
    errors: [{ pointer: "/children/0", code: "liveChildren", message: "It is a live child in 'en'", target: ids.about, locale: "en" }],
  },
};

/** The library as the fake host answers it. */
export function libraryHost(options: LibraryOptions = {}): Handler {
  return (call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    const q = url.searchParams;
    const layer = q.get("changeset");
    const readsBoth = options.twoSites && !options.oneSiteAccess;
    if (path === `${BASE}/access`)
      return ok(
        options.limitedTo
          ? limitedAccess(options.limitedTo, options.twoSites ? ["main", "events"] : ["main"])
          : accessOf({
              operations: options.previews ? [...operations, "preview.createToken"] : operations,
              approve: options.approve ?? true,
              unsited,
              ...(readsBoth ? { sites: [{ site: "main", types: [] }, { site: "events", types: [] }, ...(options.museum ? [{ site: "museum", types: [] }] : [])] } : {}),
            }),
      );
    if (path === `${BASE}/sites`)
      return ok({
        items: [
          {
            id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://library.example.com", aliases: ["library.example.org"], indexable: true,
            origins: { en: "https://library.example.com", nb: "https://library.example.com" }, localeAliases: {}, label: "Library", labels: { en: "Library", nb: "Biblioteket" },
          },
          ...(options.twoSites
            ? [
                {
                  id: "events", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: options.noEventsOrigin ? null : "https://events.example.org", aliases: [], indexable: false,
                  origins: options.noEventsOrigin ? {} : { en: "https://events.example.org" }, localeAliases: {}, label: "Events", labels: { en: "Events", nb: "Arrangementer" },
                  // No preview address here (none configured, and in Settings' story none derived from the origin either).
                  preview: null, previews: {},
                },
              ]
            : []),
          ...(options.twoSites && options.museum
            ? [
                {
                  id: "museum", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://museum.example.net", aliases: [], indexable: true,
                  origins: { en: "https://museum.example.net", nb: "https://museum.example.net" }, localeAliases: {}, label: "City Museum", labels: { en: "City Museum", nb: "Bymuseet" },
                  preview: null, previews: {},
                },
              ]
            : []),
          ...(options.hostPerLocale
            ? [
                {
                  id: "journal", locales: ["en", "nb", "sv"], defaultLocale: "en", urlStrategy: "hostPerLocale", origin: "https://journal.example.com", aliases: [], indexable: true,
                  origins: { en: "https://journal.example.com", sv: "https://journal.example.se" }, localeAliases: { en: ["example.com"], nb: [], sv: ["example.se", "www.example.se"] },
                  label: "Journal", labels: { en: "Journal", nb: "Tidsskriftet" },
                  preview: "https://journal.example.com/__aronia/preview?path=/#token={token}",
                  previews: { en: "https://journal.example.com/__aronia/preview?path=/#token={token}", sv: "https://journal.example.se/__aronia/preview?path=/#token={token}" },
                },
              ]
            : []),
        ],
      });
    if (path === `${BASE}/schema`) return ok({ hash: "h", applied: true, appliedHash: "h", manifest });
    if (path === `${BASE}/sites/events/tree`) {
      // The events site: its root page, What's on, and nothing under it in these stories.
      if (q.get("root") && q.get("depth") === "0" && q.get("root") !== eventsRoot) return notInTree;
      const items = options.eventsWithoutRoot || (q.get("root") && q.get("depth") !== "0") ? [] : [node(eventsRoot, "landingPage", "What's on", 0, null, "published", null)];
      return ok({ site: "events", changeset: layer, items, next: null });
    }
    if (path === `${BASE}/sites/museum/tree`)
      return ok({ site: "museum", changeset: layer, items: q.get("root") ? [] : [node("0195f3b0-0000-7000-8000-0000000000f1", "landingPage", "Visit the museum", 0, null, "published", null)], next: null });
    if (path === `${BASE}/sites/main/tree`) {
      const root = q.get("root");
      const level = treeLevel(root, layer);
      const itself = root && q.get("depth") === "0" ? treePage(root, layer) : null;
      if (root && q.get("depth") === "0" && itself === null) return notInTree;
      const items = itself ? [{ ...(itself as { [key: string]: Json }), depth: 0 }] : root ? [node(root, "landingPage", "", 0, null, "published", null, { hasChildren: true }), ...level] : level;
      const limitedTo = options.limitedTo;
      if (limitedTo === undefined) return ok({ site: "main", changeset: layer, items, next: null });
      // The core's per-page rights: everything at and under the grant's page, nothing elsewhere.
      // A copy goes beside its original, so not of the grant's own page.
      const rights = (n: Json) => {
        const { id: page, type, parent } = n as { id: string; type: string; parent: string | null };
        const below = typeof limitedTo === "string" ? parent === limitedTo : "type" in limitedTo ? limitedTo.type === type : limitedTo.site === "main";
        const all = below || page === limitedTo;
        return { variant: all ? everyRight : [], invariant: all ? everyRight : [], duplicate: below };
      };
      return ok({ site: "main", changeset: layer, items: items.map((n) => ({ ...(n as { [key: string]: Json }), rights: rights(n) })), next: null });
    }
    if (path.startsWith(`${BASE}/changesets/`) && call.method === "GET") {
      const id = path.split("/")[5] ?? "";
      const record = changesetRecords[id] ?? (options.withEditor ? withEditor[id] : undefined);
      return record ? ok(reviewed(record)) : undefined;
    }
    if (path === `${BASE}/changesets`) {
      if (options.empty) return ok({ items: [], next: null });
      const all = Object.values(options.withEditor ? { ...changesetRecords, ...withEditor } : changesetRecords);
      // changesets.list's `site`: those that touch it.
      const site = q.get("site");
      const pick = (keep: (c: { [key: string]: Json }) => boolean) =>
        ok({ items: all.filter((c) => keep(c) && !(q.get("finished") === "false" && c["state"] === "published") && (site === null || (c["sites"] as string[]).includes(site)) && !(options.nothingInReview && c["state"] === "in_review")), next: null });
      if (q.get("awaitingMyReview")) return pick((c) => c["state"] === "in_review" && (c["owner"] as { id: string }).id !== people.ola.id);
      if (q.get("kind") === "agent") return pick((c) => c["kind"] === "agent" && (q.get("state") === null || c["state"] === q.get("state")));
      if (q.get("owner") === "me" || q.get("author") === "me") return pick((c) => (c["owner"] as { id: string }).id === people.ola.id && (q.get("state") === null || c["state"] === q.get("state")));
      if (q.get("state")) return pick((c) => c["state"] === q.get("state"));
      return pick(() => true);
    }
    if (path === `${BASE}/entries`) {
      if (options.empty) return ok({ items: [], next: null });
      if (q.get("publishUntilFailed") === "true") return ok({ items: options.stillLive ? [stillLive] : [], next: null });
      if (q.get("editedBy") === "me") {
        // entries.find's `status`: `draft` isn't on the site, `changed` is, with edits.
        const status = q.get("status") === "draft" ? "unpublished" : q.get("status");
        return ok({ items: recent(layer).filter((e) => status === null || (e as { status: string }).status === status), next: null });
      }
      const types = q.getAll("type");
      // The pages under others, themselves too.
      const within = (q.get("within") ?? "").split(",").filter((id) => id !== "");
      if (within.length > 0)
        return ok({
          items: within.flatMap((id) => [...[treePage(id, layer)].filter((n) => n !== null), ...treeLevel(id, layer)]).filter((n) => {
            const page = n as { type: string; title: string | null };
            return q.getAll("type").flatMap((t) => t.split(",")).includes(page.type) && hasWords(page.title, q.get("q") ?? "");
          }),
          next: null,
        });
      if (types.includes("menu"))
        return ok({
          items: [
            { id: ids.mainMenu, type: "menu", locale: "en", title: "main", status: "published", site: "main", url: null, locales: ["en", "nb"], parent: null, updatedAt: ago(600) },
            { id: ids.footerMenu, type: "menu", locale: "en", title: "footer", status: "published", site: "main", url: null, locales: ["en", "nb"], parent: null, updatedAt: ago(900) },
          ],
          next: null,
        });
      if (q.get("deleted"))
        return ok({
          items: [{ id: ids.oldExhibition, type: "landingPage", locale: "en", title: "Winter exhibition", status: "published", site: "main", url: null, locales: ["en"], parent: ids.home, updatedAt: ago(60 * 30), deleted: true, unplacedChildren: 2, lastEdit: { at: ago(60 * 30), by: people.nora } }],
          next: null,
        });
      const status = q.get("status") === "draft" ? "unpublished" : q.get("status");
      const matches = (e: Json) => {
        const row = e as { title: string | null; status: string; statuses?: { status: string }[] };
        return hasWords(row.title, q.get("q") ?? "") && (status === null || row.status === status || (row.statuses ?? []).some((s) => s.status === status));
      };
      return ok({ items: typeList(types[0] ?? "article").filter(matches), next: null });
    }
    if (path === `${BASE}/entries/approvers`) return ok({ approvers });
    if (path === `${BASE}/entries/search`) {
      const text = (q.get("q") ?? "").toLowerCase();
      const hits: { id: string; type: string; title: string; url: string | null; site: string | null }[] = [
        { id: ids.gardenTalk, type: "eventPage", title: "Garden talk in April", url: "https://library.example.com/garden-talk-in-april", site: "main" },
        { id: ids.hours, type: "landingPage", title: "Opening hours", url: "https://library.example.com/opening-hours", site: "main" },
        { id: ids.springHours, type: "newsStory", title: "Spring opening hours", url: null, site: "main" },
        { id: "0195f3b0-0000-7000-8000-0000000000a3", type: "article", title: "Gardening books for spring", url: "https://library.example.com/articles/gardening-books", site: "main" },
        ...(options.twoSites
          ? [
              { id: "0195f3b0-0000-7000-8000-0000000000e1", type: "eventPage", title: "Garden party in June", url: "https://events.example.org/garden-party", site: "events" },
              { id: "0195f3b0-0000-7000-8000-0000000000a4", type: "author", title: "Garden club", url: null, site: null },
            ]
          : []),
      ].filter((h) => text.length === 0 || h.title.toLowerCase().includes(text.split(" ")[0] ?? ""));
      // entries.search's `site`: that site's entries and the shared ones.
      const site = q.get("site");
      return ok({
        items: hits.filter((h) => site === null || h.site === null || h.site === site).map((h) => ({
          entry: { id: h.id, type: h.type, locale: "en", title: h.title, status: "published", site: h.site, url: h.url, locales: ["en", "nb"], parent: h.site ? ids.home : null, updatedAt: ago(60) },
          inTitle: true,
          score: 1,
          highlights: [],
        })),
        next: null,
      });
    }
    return undefined;
  };
}

// The entry editor's story: Garden talk in April, an event page with every kind of field the library uses, in English
// and Norwegian, with its history, the pages it links to and a preview token.

const doc = (...content: Json[]): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content });
const para = (...content: Json[]): Json => ({ type: "paragraph", content });
const txt = (value: string, marks?: Json[]): Json => (marks ? { type: "text", text: value, marks } : { type: "text", text: value });

const ingrid: Json = { id: "0195f3b0-0000-7000-8000-0000000000a2", type: "author", sys: { title: "Ingrid Berg" } };

/** Garden talk in April's fields in a locale (the shared ones the same in both). */
export function gardenTalkFields(locale: "en" | "nb", changeset: string | null): { [key: string]: Json } {
  const en = locale === "en";
  return {
    slug: en ? "garden-talk-in-april" : "hagekveld-i-april",
    title: en ? "Garden talk in April" : "Hagekveld i april",
    summary: en
      ? changeset
        ? "Bring your questions about spring planting: our gardener answers them over coffee in the courtyard."
        : "Bring your questions about spring planting: our gardener answers them over coffee."
      : "Ta med spørsmålene dine om våronna: gartneren vår svarer over en kopp kaffe.",
    image: { id: "0195f3b0-0000-7000-8000-0000000003a1", type: "image", sys: { title: en ? "Snow on a mountain ridge under moving clouds" : "Snø på en fjellrygg under drivende skyer" } },
    body: en
      ? doc(
          { type: "heading", attrs: { level: 2 }, content: [txt("What to bring")] },
          para(txt("Bring your "), txt("questions", [{ type: "bold" }]), txt(" and a cutting or two. The talk is free, and there is coffee from half past five.")),
          { type: "component", attrs: { key: "q1", componentType: "quote", fields: { text: "Plant in April, and the courtyard is green by June.", by: "Ingrid Berg" } } },
          para(txt("Read about our "), txt("opening hours", [{ type: "link", attrs: { kind: "internal", ref: { id: ids.hours, type: "landingPage", sys: { title: "Opening hours" } } } }]), txt(" before you come.")),
        )
      : doc(para(txt("Ta med spørsmål og gjerne et stikling eller to. Foredraget er gratis, og det er kaffe fra halv seks."))),
    starts: changeset ? "2027-04-21T16:00:00Z" : "2027-04-14T16:00:00Z",
    place: en ? "The courtyard, by the reading room" : "Bakgården, ved lesesalen",
    speaker: ingrid,
    seats: 40,
    signUp: { kind: "external", href: "https://events.example.org/garden-talk" },
  };
}

export interface EditorOptions {
  /** The tab works in this changeset (the entry's draft there; fields it changes are marked). */
  changeset?: string | null;
  /** A publish left a conflict marker on the summary. */
  conflict?: boolean;
  /** Claude (for Kari) has the form open: the lease is its, and the form read-only until taken over. */
  agentLease?: boolean;
  /** Check for problems finds two. */
  problems?: boolean;
  /** The core's answer under grant limits (M21-B): what the reader may change here (empty lists: the page is outside them). */
  rights?: { variant: string[]; invariant: string[] };
  /** The person asks for an approval instead of publishing. */
  asks?: boolean;
  /** The page is the events site's (a second site, without a preview address here). */
  site?: "main" | "events";
}

/** Ingrid Berg, the shared author (an entry of no site) the editor's stories open with `sharedAuthorHost`. */
export const sharedAuthorId = "0195f3b0-0000-7000-8000-0000000000a2";

/** Claude's lease on the English form. */
const agentLeaseOf = (): Json => ({ locale: "en", layer: null, field: null, actor: { kind: "user", id: people.kari.id, client: "Claude" }, name: people.kari.name, since: ago(3), expiresAt: inHours(0.1) });

function gardenTalk(locale: "en" | "nb", options: EditorOptions): Json {
  const changeset = options.changeset ?? null;
  return {
    id: ids.gardenTalk,
    type: "eventPage",
    locale,
    sys: {
      site: options.site ?? "main",
      version: null,
      revision: 7,
      status: "changed",
      title: locale === "en" ? "Garden talk in April" : "Hagekveld i april",
      url: locale === "en" ? "/garden-talk-in-april" : "/nb/hagekveld-i-april",
      locales: ["en", "nb"],
      createdAt: ago(60 * 24 * 20),
      updatedAt: ago(12),
      publishedAt: ago(60 * 24 * 6),
      firstPublishedAt: ago(60 * 24 * 19),
      parent: ids.home,
      leases: options.agentLease && locale === "en" ? [agentLeaseOf()] : [],
      ...(options.rights ? { rights: options.rights } : {}),
      ...(options.conflict && locale === "en"
        ? {
            conflicts: [
              {
                field: "summary",
                base: "0195f3b0-0000-7000-8000-0000000007b1",
                published: "0195f3b0-0000-7000-8000-0000000007b2",
                theirs: "Questions about spring planting? Our gardener answers them over coffee, free for everyone.",
                mine: "Bring your questions about spring planting: our gardener answers them over coffee.",
                at: ago(25),
                locale: "en",
              },
            ],
          }
        : {}),
    },
    fields: gardenTalkFields(locale, changeset),
  };
}

const versions = (): Json => ({
  items: [
    { id: "0195f3b0-0000-7000-8000-0000000007b4", number: 9, locale: "en", kind: "checkpoint", reason: "autosave", note: null, changeset: null, actor: people.ola, createdAt: ago(40), parents: [], current: false, whole: [{ id: "0195f3b0-0000-7000-8000-0000000007b4", number: 9, locale: "en", current: false, made: true, first: false, changedFields: ["summary"] }] },
    { id: "0195f3b0-0000-7000-8000-0000000007b3", number: 8, locale: "en", kind: "checkpoint", reason: "manual", note: "Before the new summary", changeset: null, actor: people.nora, createdAt: ago(60 * 26), parents: [], current: false, whole: [{ id: "0195f3b0-0000-7000-8000-0000000007b3", number: 8, locale: "en", current: false, made: true, first: false, changedFields: ["summary"] }] },
    { id: "0195f3b0-0000-7000-8000-0000000007b2", number: 7, locale: "en", kind: "published", reason: null, note: null, changeset: null, actor: people.nora, createdAt: ago(60 * 24 * 6), parents: [], current: true, whole: [{ id: "0195f3b0-0000-7000-8000-0000000007b2", number: 7, locale: "en", current: true, made: true, first: false, changedFields: ["summary"] }] },
    { id: "0195f3b0-0000-7000-8000-0000000007b1", number: 4, locale: "en", kind: "published", reason: null, note: null, changeset: null, actor: people.ola, createdAt: ago(60 * 24 * 19), parents: [], current: false, whole: [{ id: "0195f3b0-0000-7000-8000-0000000007b1", number: 4, locale: "en", current: false, made: true, first: true, changedFields: ["summary"] }] },
  ],
  next: null,
});

const previewToken = (): Json => ({
  token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: ago(1), expiresAt: inHours(0.25), lastUsedAt: null, revokedAt: null },
  secret: "arp_storybookpreviewtoken",
});

const editorOperations = [
  ...operations,
  "entries.update",
  "entries.publish",
  "entries.diff",
  "entries.versions",
  "entries.events",
  "entries.whereUsed",
  "entries.addLocale",
  "entries.restoreVersion",
  "drafts.lease",
  "drafts.releaseLease",
  ...liveOperations,
  "drafts.discard",
  "drafts.checkpoint",
  "drafts.resolveConflicts",
  "preview.createToken",
  "changesets.validate",
  "entries.validate",
  "changesets.requestReview",
  "entries.approvers",
  "changesets.publish",
];

/** The library's host with Garden talk in April open in the entry editor. */
export function editorHost(options: EditorOptions = {}): Handler {
  const library = libraryHost(options.site === "events" ? { twoSites: true } : {});
  return (call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    const locale = url.searchParams.get("locale") === "nb" ? "nb" : "en";
    if (path === `${BASE}/access`)
      return ok(accessOf({ operations: options.asks ? [...editorOperations.filter((o) => o !== "changesets.publish"), "changesets.create", "changesets.addEntry"] : editorOperations, unsited, ...(options.asks ? { publishDirectly: false } : {}), ...(options.site === "events" ? { sites: [{ site: "main", types: [] }, { site: "events", types: [] }] } : {}) }));
    if (path === `${BASE}/entries/${ids.gardenTalk}` && call.method === "GET") return ok(gardenTalk(locale, options));
    if (path === `${BASE}/entries/${ids.gardenTalk}/leases`) {
      if (options.agentLease && locale === "en") return ok(leaseAnswer(ids.gardenTalk, call, [agentLeaseOf()], { locale }));
      return ok(leaseAnswer(ids.gardenTalk, call, [], { locale, changeset: options.changeset ?? null }));
    }
    if (path.endsWith("/leases/release")) return ok(leaseAnswer(path.split("/")[5] ?? "", call));
    if (path === `${BASE}/entries/${ids.gardenTalk}/events`) return ok({ items: [], next: null });
    if (path === `${BASE}/entries/${ids.gardenTalk}/versions`) return ok(versions());
    if (path === `${BASE}/entries/${ids.gardenTalk}/diff`)
      return ok({
        entry: ids.gardenTalk,
        type: "eventPage",
        from: "published",
        to: "draft",
        parts: [
          {
            locale: "en",
            before: true,
            after: true,
            changes: [
              { path: "summary", before: gardenTalkFields("en", null)["summary"] ?? null, after: gardenTalkFields("en", changesets.april)["summary"] ?? null },
              { path: "starts", before: "2027-04-14T16:00:00Z", after: "2027-04-21T16:00:00Z" },
            ],
          },
        ],
      });
    if (path === `${BASE}/entries/${ids.gardenTalk}/publish`) {
      if (options.problems)
        return {
          status: 422,
          body: {
            type: "about:blank",
            title: "Not valid",
            status: 422,
            code: "validation",
            reason: "invalidContent",
            detail: "The entry can't be published as it is.",
            errors: [
              { pointer: "/fields/summary", code: "maxLength", message: "Summary is longer than 300 characters.", entry: ids.gardenTalk, locale: "en" },
              { pointer: "/fields/place", code: "requiredMissing", message: "Place is required to publish.", entry: ids.gardenTalk, locale: "nb" },
            ],
          },
        };
      return {
        status: 200,
        headers: { "aronia-confirm-token": "ct_publish" },
        body: {
          entry: gardenTalk("en", options),
          draft: null,
          changes: [{ path: "summary", before: "Bring your questions about spring planting.", after: gardenTalkFields("en", null)["summary"] ?? null }],
          sideEffects: [],
          warnings: [],
          links: { preview: null, admin: null, live: null },
          undo: null,
        },
      };
    }
    if (path === `${BASE}/preview-tokens`) return { status: 201, body: previewToken() };
    if (path.startsWith(`${BASE}/entries/`) && path.endsWith("/references")) return ok({ items: [], next: null });
    if (path === `${BASE}/entries/${ids.gardenTalk}/drafts`)
      return ok({ entry: ids.gardenTalk, items: [["en", people.ola, 12], ["nb", people.nora, 90]].map(([locale, by, minutes]) => ({ changeset: null, locale: locale as string, revision: 7, changedFields: ["summary"], conflicts: 0, updatedBy: by as Json, updatedAt: ago(minutes as number) })), changes: [] });
    if (path.startsWith(`${BASE}/entries/`) && path.endsWith("/drafts")) return ok({ entry: path.split("/").at(-2)!, items: [], changes: [] });
    if (path.startsWith(`${BASE}/entries/`) && call.method === "GET" && path.split("/").length === 6) {
      const id = path.split("/")[5]!;
      const titles: { [id: string]: [string, string] } = { "0195f3b0-0000-7000-8000-0000000000a2": ["author", "Ingrid Berg"], "0195f3b0-0000-7000-8000-0000000003a1": ["image", "Snow on a mountain ridge under moving clouds"], [ids.hours]: ["landingPage", "Opening hours"] };
      const known = titles[id];
      if (known)
        return ok({
          id,
          type: known[0],
          locale: known[0] === "landingPage" ? "en" : null,
          sys: { site: "main", version: null, revision: 1, status: "published", title: known[1], url: null, locales: [], createdAt: ago(9000), updatedAt: ago(9000), publishedAt: ago(9000), firstPublishedAt: ago(9000), parent: null, leases: [] },
          fields: known[0] === "author" ? { name: known[1] } : { alt: known[1] },
        });
    }
    return library(call);
  };
}

// The rest of the admin's pages (M16-D): a changeset's page and its review (entries with their changed fields, a
// conflict, the rendered diff, review steps), publishing and scheduling, the media library and an image's form, People,
// Settings with passkeys and connections, and a schema plan.

const by = (who: { kind: string; id: string; client: string | null; name: string }): Json => ({ kind: who.kind, id: who.id, client: who.client, name: who.name });

/** A changeset's review state; `requested` by Nora (or the owner) with a comment. */
function reviewOf(id: string, state: string, owner: Json, options: { approved?: boolean; stale?: boolean; rejected?: boolean; approve?: boolean; unreadable?: boolean } = {}): { [key: string]: Json } {
  const requested = state === "in_review" || state === "approved" || state === "scheduled" || options.rejected;
  const requester = owner as { kind: string; id: string; client: string | null; name: string };
  const history: Json[] = [];
  if (requested) history.push({ kind: "requested", by: by(requester), at: ago(50), contentHash: "c0ffee", method: null, comment: "Ready for a look before the newsletter goes out on Friday." });
  if (options.approved) history.push({ kind: "approved", by: by(people.ola), at: ago(20), contentHash: "c0ffee", method: "passkey", comment: "Looks good. The April date is right." });
  if (options.rejected) history.push({ kind: "rejected", by: by(people.ola), at: ago(15), contentHash: "c0ffee", method: null, comment: "The opening hours for Easter are missing." });
  return {
    requested: requested ? { by: by(requester), at: ago(50), contentHash: "c0ffee", comment: "Ready for a look before the newsletter goes out on Friday." } : null,
    approvals: options.approved ? [{ by: by(people.ola), at: ago(20), method: "passkey", contentHash: "c0ffee", current: !options.stale, comment: "Looks good. The April date is right." }] : [],
    rejected: options.rejected ? { by: by(people.ola), at: ago(15), contentHash: "c0ffee", comment: "The opening hours for Easter are missing." } : null,
    approved: (options.approved ?? false) && !options.stale,
    approvalStale: options.stale ?? false,
    approvalPath: `/admin/changesets/${id}`,
    history,
    ...(state === "open" || state === "in_review" ? { approvers: { ...approvers, you: (options.approve ?? true) && !options.unreadable } } : {}),
    authors: [{ ...(owner as { [key: string]: Json }), agent: requester.client !== null, firstAt: ago(60 * 24) }, ...(id === changesets.newsletter ? [{ ...people.kari, agent: false, firstAt: ago(60 * 5) }] : [])],
  };
}

/** The entries a changeset holds, as changesets.get lists them. */
function changesetEntries(id: string): Json[] {
  if (id === changesets.claude)
    return [{ id: ids.about, type: "landingPage", title: "About us", created: false, parts: [{ locale: "nb", revision: 4, changedFields: ["title"], conflicts: [] }], changes: [] }];
  return [
    {
      id: ids.gardenTalk,
      type: "eventPage",
      title: "Garden talk in April",
      created: false,
      parts: [
        { locale: "en", revision: 9, changedFields: ["summary", "starts", "body"], conflicts: id === changesets.april ? [{ path: "summary" }] : [] },
        { locale: "nb", revision: 5, changedFields: ["summary"], conflicts: [] },
      ],
      changes: [],
    },
    { id: ids.springHours, type: "newsStory", title: "Spring opening hours", created: true, parts: [{ locale: "en", revision: 2, changedFields: ["slug", "title"], conflicts: [] }], changes: [{ kind: "create", locale: null }] },
    { id: ids.board, type: "landingPage", title: "Board members", created: false, parts: [], changes: [{ kind: "move", locale: null }] },
  ];
}

export interface ChangesetOptions {
  /** changesets.removeEntry refuses every entry but Spring opening hours: that page was created under it (draftedChildren). */
  removeRefused?: boolean;
  /** The changeset's state (default: the record's). */
  state?: string;
  /** Approved as it is; or approved, then changed (stale). */
  approved?: boolean;
  stale?: boolean;
  rejected?: boolean;
  /**
   * It was sent back before, by the person signed in or somebody else: one sentence of Garden talk changed since, Spring opening
   * hours was added, Board members is as it was, and one entry was taken out. `same`: nothing changed since.
   */
  since?: "mine" | "other" | "same";
  /** It changes when Garden talk comes off the site: the whole entry, and sooner in Norwegian. */
  endTimes?: boolean;
  /** Validation finds problems. */
  invalid?: boolean;
  /** Garden talk in April refers to a page that isn't on the site, or in the changeset. */
  notLive?: boolean;
  /** A picture in it has no description. */
  withoutText?: boolean;
  /** Validation finds a loop of pages: the changeset's moves and the published tree put each under the next. */
  loop?: boolean;
  /** The diff is still loading (it never answers). */
  loading?: boolean;
  /** The changeset can't be read. */
  missing?: boolean;
  /** Publishing is refused for want of approval. */
  needsApproval?: boolean;
  /** Whether the person may approve (default: they may). */
  approve?: boolean;
  /** Board members is on a site the person doesn't read: the core says that it is changed, and nothing of it. */
  unreadable?: boolean;
  /** Its text changes hold lines of code far wider than a phone, and publishing lists this many entries. */
  long?: number;
}

/** A changeset as changesets.get answers, with its entries, review and conflicts. */
export function changesetView(id: string, options: ChangesetOptions = {}): { [key: string]: Json } {
  const record = changesetRecords[id] ?? withEditor[id] ?? changesetRecords[changesets.newsletter]!;
  const state = options.state ?? (record["state"] as string);
  const entries = changesetEntries(id).map((e) => ((e as { id: string }).id === ids.board && options.unreadable ? { ...withheld, id: ids.board, type: "landingPage" } : e));
  return {
    ...record,
    state,
    failure: state === "failed" ? { code: "validation", detail: "Spring opening hours has no slug in Norwegian." } : null,
    entries,
    conflicts: id === changesets.april ? 1 : 0,
    review: reviewOf(id, state, record["owner"] ?? people.nora, options),
  };
}

const rich = (...paragraphs: string[]): Json => doc(...paragraphs.map((p) => para(txt(p))));

const codeBlock = (text: string): Json => ({ type: "codeBlock", attrs: { language: "sh" }, content: [txt(text)] });

const longLine = (year: number): string => `curl --request POST "https://cms.example.com/api/events" --header "Content-Type: application/json" --data '{"title":"Garden talk in April","starts":"${year}-04-21T16:00:00Z","place":"The courtyard"}'`;

/** A text with a line of code far wider than a phone, changed and unchanged. */
const longCode = {
  before: doc(para(txt("Add the talk to your own calendar:")), codeBlock(longLine(2026)), para(txt("Or ask at the desk.")), codeBlock(longLine(2025))),
  after: doc(para(txt("Add the talk to your own calendar:")), codeBlock(longLine(2027)), para(txt("Or ask at the desk.")), codeBlock(longLine(2025))),
};

/** An entry of a site the person doesn't read, but for its id and type. */
const withheld = { title: null, created: false, parts: [], changes: [], unreadable: true };

/** What publishing a changeset changes, by entry and locale (changesets.diff). */
export function changesetDiff(id: string, options: ChangesetOptions = {}): Json {
  const view = changesetView(id, options);
  let items: Json[] =
    id === changesets.claude
      ? [{ entry: ids.about, type: "landingPage", title: "About us", created: false, parts: [{ locale: "nb", changes: [{ path: "title", before: "Om oss", after: "Om biblioteket" }], conflicts: [] }], changes: [] }]
      : [
          {
            entry: ids.gardenTalk,
            type: "eventPage",
            title: "Garden talk in April",
            created: false,
            parts: [
              {
                locale: "en",
                changes: [
                  { path: "summary", before: gardenTalkFields("en", null)["summary"] ?? null, after: gardenTalkFields("en", changesets.april)["summary"] ?? null },
                  { path: "starts", before: "2027-04-14T16:00:00Z", after: "2027-04-21T16:00:00Z" },
                  {
                    path: "body",
                    before: rich("Bring your questions and a cutting or two. The talk is free.", "Read about our opening hours before you come."),
                    after: rich("Bring your questions and a cutting or two. The talk is free, and there is coffee from half past five.", "Read about our opening hours before you come.", "The courtyard is step-free; ask at the desk for a chair."),
                    ...(options.long === undefined ? {} : longCode),
                  },
                ],
                conflicts: id === changesets.april ? [{ path: "summary" }] : [],
              },
              { locale: "nb", changes: [{ path: "summary", before: "Ta med spørsmålene dine om våronna.", after: gardenTalkFields("nb", null)["summary"] ?? null }], conflicts: [] },
            ],
            changes: [],
          },
          {
            entry: ids.springHours,
            type: "newsStory",
            title: "Spring opening hours",
            created: true,
            parts: [{ locale: "en", changes: [{ path: "slug", before: null, after: "spring-opening-hours" }, { path: "title", before: null, after: "Spring opening hours" }], conflicts: [] }],
            changes: [{ kind: "create", locale: null }],
          },
          {
            entry: ids.board,
            type: "landingPage",
            title: "Board members",
            created: false,
            parts: [],
            changes: [{ kind: "move", locale: null }, { kind: "visibility", locale: null }],
            visibility: { before: ["members"], after: ["public"], widens: true, pages: [{ entry: ids.board, before: [["members"]], after: [], widens: true }], count: 3 },
          },
        ];
  if (options.unreadable) items = items.map((e) => ((e as { entry: string }).entry === ids.board ? { ...withheld, entry: ids.board, type: "landingPage" } : e));
  if (options.endTimes) {
    items = items.map((e) =>
      (e as { entry: string }).entry === ids.gardenTalk
        ? {
            ...(e as { [key: string]: Json }),
            changes: [{ kind: "publishUntil", locale: null }, { kind: "publishUntil", locale: "nb" }],
            publishUntil: { parts: [{ locale: null, before: "2027-04-20T16:00:00Z", after: "2027-05-01T16:00:00Z" }, { locale: "nb", before: null, after: "2027-04-25T16:00:00Z" }] },
          }
        : e,
    );
  }
  const { since } = options;
  const sinceOf: { [entry: string]: Json } = {
    [ids.gardenTalk]: {
      read: true,
      around: false,
      parts: [
        {
          locale: "en",
          read: true,
          changes: [
            {
              path: "body",
              before: rich("Bring your questions and a cutting or two. The talk is free, and there is coffee.", "Read about our opening hours before you come.", "The courtyard is step-free; ask at the desk for a chair."),
              after: rich("Bring your questions and a cutting or two. The talk is free, and there is coffee from half past five.", "Read about our opening hours before you come.", "The courtyard is step-free; ask at the desk for a chair."),
            },
          ],
        },
      ],
    },
    [ids.springHours]: { read: false, around: false, parts: [] },
    [ids.board]: { read: true, around: false, parts: [] },
  };
  const compared: { [key: string]: Json } =
    since === undefined
      ? {}
      : { since: { kind: "rejected", by: since === "other" ? people.nora : people.ola, at: ago(60 * 5), contentHash: since === "same" ? "c0ffee" : "decaf", removed: since === "same" ? [] : [{ entry: ids.contact, title: "Contact us" }] } };
  const entries = since === undefined ? items : items.map((e) => ({ ...(e as { [key: string]: Json }), since: since === "same" ? { read: true, around: false, parts: [] } : sinceOf[(e as { entry: string }).entry]! }));
  return { changeset: id, contentHash: "c0ffee", state: view["state"] ?? "open", review: view["review"] ?? null, total: items.length, next: null, entries, ...compared };
}

/** The changeset puts Board members under About us, published since under Board members. */
const loopProblem: Json = {
  code: "validation",
  reason: "treeCycle",
  title: "The changeset's moves make a loop of pages",
  detail: `The changeset puts '${ids.board}' under '${ids.about}', which would itself be under '${ids.board}' once it publishes, so the page would be its own ancestor.`,
  hint: "In the changeset, move one of these pages out of the loop, under a page that isn't one of them or below them (entries.move with the changeset).",
  fix: null,
  errors: [{ pointer: "/parent", code: "treeCycle", message: "The parent is in the page's subtree", entry: ids.board }],
  extensions: {
    pages: [
      { entry: ids.board, type: "landingPage", title: "Board members" },
      { entry: ids.about, type: "landingPage", title: "About us" },
    ],
    acrossLayers: true,
  },
};

/** What the core says of a reference that will lead nowhere, and of a picture without a description. */
const notLiveWarnings = (options: ChangesetOptions): Json[] => [
  ...(options.notLive ? [{ code: "refNotLive", path: "/fields/image", message: "It won't be live.", count: null, entries: null, entry: ids.gardenTalk, target: ids.volunteer, locales: ["en"] }] : []),
  ...(options.withoutText ? [{ code: "pictureWithoutText", path: "/fields/image", message: "It has no alt.", count: null, entries: null, entry: ids.gardenTalk, target: ids.volunteer, locales: ["en"] }] : []),
];

/** changesets.validate: valid, or every problem publishing would hit, grouped by entry. */
function validationOf(options: ChangesetOptions): Json {
  if (options.loop) return { valid: false, contentHash: "c0ffee", problem: loopProblem, problems: [{ entry: ids.board, problem: loopProblem }], problemCount: 1, warnings: [] };
  if (!options.invalid) return { valid: true, problem: null, contentHash: "c0ffee", problems: [], problemCount: 0, warnings: notLiveWarnings(options) };
  const springHours = {
    type: "about:blank",
    title: "The entry can't be published",
    status: 422,
    code: "validation",
    reason: "requiredMissing",
    detail: "Entry Spring opening hours has no slug in Norwegian.",
    hint: "Set 'slug' on the draft, then publish again.",
    errors: [{ pointer: "/fields/slug", code: "requiredMissing", message: "Slug is required to publish.", entry: ids.springHours, locale: "nb" }],
  };
  const gardenTalk = {
    type: "about:blank",
    title: "The entry can't be published",
    status: 422,
    code: "validation",
    reason: "fieldInvalid",
    detail: "Summary is longer than 300 characters in English.",
    hint: "Set 'summary' within the limit on the draft, then publish again.",
    errors: [{ pointer: "/fields/summary", code: "maxLength", message: "Summary is longer than 300 characters.", entry: ids.gardenTalk, locale: "en" }],
  } as Json;
  return {
    valid: false,
    contentHash: "c0ffee",
    problem: springHours as Json,
    problems: [
      { entry: ids.springHours, problem: springHours },
      { entry: ids.gardenTalk, problem: gardenTalk },
    ],
    problemCount: 2,
    warnings: notLiveWarnings(options),
  };
}

/** changesets.publish as a dry run: each entry it publishes, with its languages and addresses. */
function publishPlan(id: string, { long = 0, ...options }: ChangesetOptions = {}): Json {
  const view = changesetView(id);
  const more = Array.from({ length: Math.max(0, long - 3) }, (_, i) => ({ entry: ids.springHours, type: "newsStory", published: [{ locale: "en", version: `v${i + 4}`, number: 1 }], unpublished: [], lifecycle: "create", routes: [{ site: "main", locale: "en", path: `/news/spring-opening-hours-${i + 2}` }] }));
  return {
    changeset: view,
    entries: [
      { entry: ids.gardenTalk, type: "eventPage", published: [{ locale: "en", version: "v1", number: 10 }, { locale: "nb", version: "v2", number: 6 }], unpublished: [], lifecycle: "update", routes: [{ site: "main", locale: "en", path: "/garden-talk-in-april" }, { site: "main", locale: "nb", path: "/nb/hagekveld-i-april" }] },
      { entry: ids.springHours, type: "newsStory", published: [{ locale: "en", version: "v3", number: 1 }], unpublished: [], lifecycle: "create", routes: [{ site: "main", locale: "en", path: "/news/spring-opening-hours" }] },
      { entry: ids.board, type: "landingPage", published: [], unpublished: [], lifecycle: "move", routes: [{ site: "main", locale: "en", path: "/about-us/board-members" }] },
      ...more,
    ],
    dryRun: true,
    warnings: notLiveWarnings(options),
  };
}

const problemOf = (status: number, code: string, reason: string, detail: string, hint: string, extra: { [key: string]: Json } = {}): Answer => ({ status, body: { type: "about:blank", title: "Refused", status, code, reason, detail, hint, ...extra } });

const changesetOperations = [
  ...operations,
  "changesets.diff",
  "changesets.validate",
  "entries.validate",
  "changesets.update",
  "changesets.removeEntry",
  "changesets.requestReview",
  "entries.approvers",
  "changesets.schedule",
  "changesets.unschedule",
  "changesets.publish",
  "changesets.abandon",
  "changesets.reject",
  "entries.update",
  "preview.createToken",
];

/** The library's host with a changeset's page open: changesets.get, diff, validate, and the publish, schedule and abandon dry runs. */
export function changesetHost(id: string, options: ChangesetOptions & LibraryOptions = {}): Handler {
  const library = libraryHost(options);
  return (call: Call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    const dry = new URL(call.path, "https://cms.example.com").searchParams.get("dryRun") === "true";
    if (path === `${BASE}/access`) return ok(accessOf({ operations: changesetOperations, approve: options.approve ?? true }));
    if (path === `${BASE}/changesets/${id}` && call.method === "GET") return options.missing ? problemOf(404, "not_found", "changesetNotFound", "No changeset has that id.", "Check the link.") : ok(changesetView(id, options));
    if (path === `${BASE}/changesets/${id}/diff`) return options.loading ? new Promise<Answer>(() => undefined) : ok(changesetDiff(id, options));
    if (path === `${BASE}/changesets/${id}/validate`) return ok(validationOf(options));
    // What a published changeset published (M24-B2): its page lists it.
    if (path === `${BASE}/changesets/${id}/compare` && id === changesets.published) return ok(publishedComparison());
    if (path === `${BASE}/changesets/${id}/publish`) {
      if (options.needsApproval) return problemOf(409, "refused", "approvalRequired", "This changeset needs a person's approval before it is published.", "Request a review.");
      if (options.invalid) return { status: 422, body: (validationOf(options) as { problem: Json }).problem };
      return dry ? { status: 200, headers: { "aronia-confirm-token": "ct_publish" }, body: publishPlan(id, options) } : ok({ ...(publishPlan(id, options) as { [key: string]: Json }), dryRun: false });
    }
    if (path === `${BASE}/changesets/${id}/schedule`) return dry ? { status: 200, headers: { "aronia-confirm-token": "ct_schedule" }, body: { changeset: changesetView(id, { state: "scheduled" }), warnings: [] } } : ok({ changeset: changesetView(id, { state: "scheduled" }), warnings: [] });
    if (options.removeRefused && path.startsWith(`${BASE}/changesets/${id}/entries/`) && path.endsWith("/remove") && !path.includes(ids.springHours)) {
      return problemOf(422, "validation", "draftedChildren", `1 page(s) sit under it in the changeset (${ids.springHours}).`, "Remove those pages from the changeset first (changesets.removeEntry), or move them under another page.", {
        children: [ids.springHours],
        errors: [{ pointer: "/children/0", code: "draftedChildren", message: `Entry '${ids.springHours}' is drafted under it` }],
      });
    }
    if (path === `${BASE}/changesets/${id}/abandon`) return { status: 200, headers: { "aronia-confirm-token": "ct_abandon" }, body: { ...changesetView(id), state: "abandoned" } };
    return library(call);
  };
}

// Comparing a changeset on its pages (M24): the changeset's host with each entry's page before and after (Garden talk
// changed in place, Spring opening hours new, Board members moved), Garden talk used by the front page and by the main
// menu (which has no page), and preview tokens of both kinds.

export interface CompareOptions extends ChangesetOptions {
  /** Garden talk was edited in the changeset once more, in English: its Reviewed tick goes. */
  edited?: boolean;
  /** preview.createToken answers this for a published-only token instead (an older host, say). */
  publishedRefused?: boolean;
}

/** The pages of the changeset's entries: their address as published (null: none) and in the changeset. */
export const comparePages: { [id: string]: { title: string; type: string; before: string | null; after: string | null } } = {
  [ids.gardenTalk]: { title: "Garden talk in April", type: "eventPage", before: "/garden-talk-in-april", after: "/garden-talk-in-april" },
  [ids.springHours]: { title: "Spring opening hours", type: "newsStory", before: null, after: "/news/spring-opening-hours" },
  [ids.board]: { title: "Board members", type: "landingPage", before: "/board-members", after: "/about-us/board-members" },
};

/** The changeset's host with what the compare route reads (changesets.get and diff, entries.get on both sides, where used, tokens). */
export function compareHost(id: string = changesets.newsletter, options: CompareOptions & LibraryOptions = {}): Handler {
  const review = changesetHost(id, options);
  return (call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    if (path === `${BASE}/access`) return ok(accessOf({ operations: [...changesetOperations, "entries.get", "entries.whereUsed", "sites.tree"], approve: options.approve ?? true }));
    if (path === `${BASE}/changesets/${id}/diff` && options.edited) {
      const diff = changesetDiff(id, options) as { entries: { entry: string; parts: { changes: Json[] }[] }[] };
      const entries = diff.entries.map((e) => (e.entry === ids.gardenTalk ? { ...e, parts: e.parts.map((p, i) => (i === 0 ? { ...p, changes: [...p.changes, { path: "place", before: "The hall", after: "The garden" }] } : p)) } : e));
      return ok({ ...diff, entries } as unknown as Json);
    }
    if (path === `${BASE}/preview-tokens`) {
      const published = (call.body as { published?: Json } | null)?.published === true;
      if (published && options.publishedRefused) return problemOf(400, "usage", "badInput", "published isn't an input this host takes.", "Update the host.");
      return { status: 201, body: previewToken() };
    }
    const entryMatch = /^\/api\/authoring\/v1\/entries\/([^/]+)$/.exec(path);
    if (entryMatch && call.method === "GET") {
      const entry = entryMatch[1]!;
      const known = comparePages[entry];
      if (known) {
        const inChangeset = url.searchParams.get("changeset") !== null;
        const at = inChangeset ? known.after : known.before;
        if (!inChangeset && known.before === null) return problemOf(404, "not_found", "entryNotFound", "No entry has that id here.", "Check the id.");
        return ok({
          id: entry,
          type: known.type,
          locale: "en",
          sys: { site: "main", version: null, revision: 3, status: at === null ? "unpublished" : inChangeset ? "changed" : "published", title: known.title, url: at, locales: ["en"], createdAt: ago(9000), updatedAt: ago(30), publishedAt: ago(9000), firstPublishedAt: ago(9000), parent: null, leases: [] },
          fields: { title: known.title },
        });
      }
    }
    if (path === `${BASE}/entries/${ids.gardenTalk}/references`) {
      const summary = (rowId: string, type: string, title: string, at: string | null): Json => ({ id: rowId, type, locale: at === null ? null : "en", title, status: "published", site: "main", url: at, locales: ["en"], parent: null, updatedAt: ago(600) });
      const row = (rowId: string, type: string, title: string, at: string | null): Json => ({
        from: { id: rowId, type, sys: { title, url: at } },
        to: { id: ids.gardenTalk, type: "eventPage", sys: { title: "Garden talk in April", url: "/garden-talk-in-april" } },
        locale: at === null ? null : "en",
        path: at === null ? "items[k:a1].link" : "sections[k:s1].events[0]",
        kind: "reference",
        required: false,
        published: true,
        draft: true,
        summary: summary(rowId, type, title, at),
      });
      return ok({ items: [row(ids.home, "landingPage", "Welcome to the library", "/"), row(ids.mainMenu, "menu", "Main menu", null)], next: null });
    }
    if (path.startsWith(`${BASE}/entries/`) && path.endsWith("/references")) return ok({ items: [], next: null });
    return review(call);
  };
}

// Comparing a published changeset (M24-B2): Holiday closing, published, as changesets.compare answers it. Garden talk changed
// (and published again since, by Ola), Spring opening hours created, Board members moved from /board-members, Reading room
// unpublished, Contact changed with the version it replaced missing; each part's versions, the field changes between them
// (entries.diff), and version-overlay tokens, one secret each so a new one is a new link.

export interface PublishedCompareOptions extends LibraryOptions {
  /** The Query API calls the tokens outdated: the first only (`once`: the one made again reads), or every one (`always`). */
  outdated?: "once" | "always";
  /** changesets.compare answers no entries. */
  empty?: boolean;
}

/** A version id for a part of an entry, by a letter (b: before, a: after, c: current). */
const versionOf = (entry: string, side: string): string => `0195f3b0-0000-7000-8000-0000000${side}${entry.slice(-4)}`.slice(0, 36);

/** The published changeset's entries as changesets.compare lists them. */
export function publishedComparison(): { [key: string]: Json } {
  const part = (entry: string, before: boolean, after: boolean, again = false): Json => ({
    locale: "en",
    before: before ? versionOf(entry, "b") : null,
    after: after ? versionOf(entry, "a") : null,
    current: again ? versionOf(entry, "c") : after ? versionOf(entry, "a") : null,
  });
  const pageOf = (path: string | null, previousPath: string | null = null): Json => ({ site: "main", locale: "en", path, key: "a0", previousPath });
  return {
    changeset: changesets.published,
    state: "published",
    publishedAt: ago(20),
    publishedBy: { ...people.kari },
    visibility: "current",
    total: 5,
    next: null,
    entries: [
      { entry: ids.gardenTalk, type: "eventPage", title: "Garden talk in April", kind: "changed", parts: [part(ids.gardenTalk, true, true, true)], pages: [pageOf("/garden-talk-in-april")], changedAgain: { by: { ...people.ola }, at: ago(5) }, beforeMissing: false },
      { entry: ids.springHours, type: "newsStory", title: "Spring opening hours", kind: "created", parts: [part(ids.springHours, false, true)], pages: [pageOf("/news/spring-opening-hours")], changedAgain: null, beforeMissing: false },
      { entry: ids.readingRoom, type: "newsStory", title: "New reading room opens", kind: "unpublished", parts: [part(ids.readingRoom, true, false)], pages: [pageOf(null, "/news/new-reading-room-opens")], changedAgain: null, beforeMissing: false },
      { entry: ids.board, type: "landingPage", title: "Board members", kind: "moved", parts: [part(ids.board, true, true)], pages: [pageOf("/about-us/board-members", "/board-members")], changedAgain: null, beforeMissing: false },
      { entry: ids.contact, type: "landingPage", title: "Contact", kind: "changed", parts: [{ locale: "en", before: null, after: versionOf(ids.contact, "a"), current: versionOf(ids.contact, "a") }], pages: [pageOf("/contact")], changedAgain: null, beforeMissing: true },
    ],
  };
}

/** The changeset's host for a published changeset's compare route and page: changesets.compare, entries.diff between versions, tokens. */
export function publishedCompareHost(options: PublishedCompareOptions = {}): Handler {
  const id = changesets.published;
  const review = changesetHost(id, options);
  let tokens = 0;
  const outdatedSecrets = new Set<string>();
  return (call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    if (path === `${BASE}/access`) return ok(accessOf({ operations: [...changesetOperations, "entries.get", "entries.whereUsed", "entries.diff", "sites.tree"], approve: true }));
    if (path === `${BASE}/changesets/${id}/compare`) {
      const all = publishedComparison();
      return ok(options.empty ? { ...all, entries: [], total: 0 } : all);
    }
    if (path === `${BASE}/preview-tokens`) {
      tokens += 1;
      const secret = `arp_publishedcompare${tokens}`;
      if (options.outdated === "always" || (options.outdated === "once" && tokens <= 2)) outdatedSecrets.add(secret);
      const body = previewToken() as { [key: string]: Json };
      return { status: 201, body: { ...body, secret } };
    }
    if (path === "/api/query/v1/sites/main/resolve") {
      const bearer = (call.authorization ?? "").replace(/^Bearer /, "");
      if (outdatedSecrets.has(bearer)) return problemOf(409, "conflict", "previewOutdated", "The preview token reads a version overlay built for a model that is no longer applied.", "Make a new preview token with the same versions.");
      return ok({ kind: "entry", entry: { id: ids.home, locale: "en" }, route: { locale: "en" } });
    }
    // An entry as the version it replaced (`id@version`): Garden talk had another title before.
    if (decodeURIComponent(path) === `${BASE}/entries/${ids.gardenTalk}@${versionOf(ids.gardenTalk, "b")}`) return ok({
        id: ids.gardenTalk,
        type: "eventPage",
        locale: "en",
        sys: { site: "main", version: versionOf(ids.gardenTalk, "b"), revision: 2, status: "changed", title: "Garden talk in March", url: "/garden-talk-in-april", locales: ["en"], createdAt: ago(9000), updatedAt: ago(9000), publishedAt: ago(9000), firstPublishedAt: ago(9000), parent: null, leases: [] },
        fields: { title: "Garden talk in March" },
      });
    const diff = /^\/api\/authoring\/v1\/entries\/([^/]+)\/diff$/.exec(path);
    if (diff) {
      const entry = diff[1]!;
      const from = url.searchParams.get("from") ?? "published";
      const to = url.searchParams.get("to") ?? "draft";
      const changes: Json[] =
        entry === ids.gardenTalk
          ? [
              { path: "summary", before: "A talk on growing in small spaces.", after: "A talk on growing in small spaces, with coffee." },
              { path: "starts", before: "2027-04-14T16:00:00Z", after: "2027-04-21T16:00:00Z" },
            ]
          : entry === ids.springHours
            ? [
                { path: "title", before: null, after: "Spring opening hours" },
                { path: "summary", before: null, after: "Longer evenings from April." },
              ]
            : entry === ids.board
              ? [{ path: "slug", before: "board-members", after: "board-members" }]
              : [{ path: "title", before: "Contact", after: "Contact us" }];
      return ok({ entry, type: "landingPage", from, to, parts: [{ locale: "en", before: from !== "none", after: true, changes }] });
    }
    if (path.startsWith(`${BASE}/entries/`) && path.endsWith("/references")) return ok({ items: [], next: null });
    return review(call);
  };
}

/**
 * The shared author Ingrid Berg in the editor (two sites), for someone whose grant is limited to the library's site: the
 * core says they may change nothing of it (sys.rights empty), so it opens read-only as shared across sites. Garden talk
 * uses it.
 */
export function sharedAuthorHost(): Handler {
  const editor = editorHost();
  const library = libraryHost({ twoSites: true, oneSiteAccess: true });
  return (call: Call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/sites`) return library(call);
    if (path === `${BASE}/entries/${sharedAuthorId}` && call.method === "GET")
      return ok({
        id: sharedAuthorId,
        type: "author",
        locale: null,
        sys: {
          site: null, version: null, revision: 2, status: "published", title: "Ingrid Berg", url: null, locales: [], createdAt: ago(60 * 24 * 90), updatedAt: ago(60 * 49), publishedAt: ago(60 * 49),
          firstPublishedAt: ago(60 * 24 * 90), parent: null, leases: [], rights: { variant: [], invariant: [] },
        },
        fields: { name: "Ingrid Berg" },
      });
    if (path === `${BASE}/entries/${sharedAuthorId}/versions` || path === `${BASE}/entries/${sharedAuthorId}/events`) return ok({ items: [], next: null });
    if (path === `${BASE}/entries/${sharedAuthorId}/references`) return ok({ items: [], next: null });
    return editor(call);
  };
}

// The media fixtures: a tiny valid WebM and a generated WAV, served with HTTP range support so the video and audio
// players' addresses answer bytes as the real uploads content endpoint does.
const WEBM_BASE64 = "GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwEAAAAAAAKlEU2bdLpNu4tTq4QVSalmU6yBoU27i1OrhBZUrmtTrIHWTbuMU6uEElTDZ1OsggEjTbuMU6uEHFO7a1OsggKP7AEAAAAAAABZAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmsCrXsYMPQkBNgIxMYXZmNjIuMy4xMDBXQYxMYXZmNjIuMy4xMDBEiYhAdAAAAAAAABZUrmvIrgEAAAAAAAA/14EBc8WICGX1bu9Y4LmcgQAitZyDdW5kiIEAhoVWX1ZQOIOBASPjg4QCYloA4JCwgUC6gSSagQJVsIRVuYEBElTDZ/tzc59jwIBnyJlFo4dFTkNPREVSRIeMTGF2ZjYyLjMuMTAwc3PWY8CLY8WICGX1bu9Y4LlnyKFFo4dFTkNPREVSRIeUTGF2YzYyLjExLjEwMCBsaWJ2cHhnyKFFo4hEVVJBVElPTkSHkzAwOjAwOjAwLjMyMDAwMDAwMAAfQ7Z1QObngQCjuoEAAIDQAgCdASpAACQAAEcIhYWIhYSIAgICdPJmuLzzMeb6QP79Aa//1dt//q7b//V23/V20YTSR2CjloEAKADRAQABEBAAGAAYWC/0AAiMAACjloEAUADRAQABEBAAGAAYWC/0AAiMAACjloEAeADRAQABEBAAGAAYWC/0AAiMAACjloEAoADRAQABEBAAGAAYWC/0AAiMAACjloEAyADRAQABEBAAGAAYWC/0AAiMAACjloEA8ADRAQABEBAAGAAYWC/0AAiMAACjlYEBGACxAQABEBAUYABhYL/QACIwABxTu2uRu4+zgQC3iveBAfGCAaPwgQM=";

/** A tiny valid WebM video (one VP8 frame). */
export const fixtureWebm = (): Uint8Array => Uint8Array.from(atob(WEBM_BASE64), (c) => c.charCodeAt(0));

/** A short 440 Hz mono PCM WAV, generated in code. */
export function fixtureWav(seconds = 0.25, sampleRate = 8000): Uint8Array {
  const samples = Math.round(seconds * sampleRate);
  const dataSize = samples * 2;
  const bytes = new Uint8Array(44 + dataSize);
  const view = new DataView(bytes.buffer);
  const text = (at: number, value: string) => {
    for (let i = 0; i < value.length; i++) bytes[at + i] = value.charCodeAt(i);
  };
  text(0, "RIFF");
  view.setUint32(4, 36 + dataSize, true);
  text(8, "WAVE");
  text(12, "fmt ");
  view.setUint32(16, 16, true);
  view.setUint16(20, 1, true);
  view.setUint16(22, 1, true);
  view.setUint32(24, sampleRate, true);
  view.setUint32(28, sampleRate * 2, true);
  view.setUint16(32, 2, true);
  view.setUint16(34, 16, true);
  text(36, "data");
  view.setUint32(40, dataSize, true);
  for (let i = 0; i < samples; i++) view.setInt16(44 + i * 2, Math.round(Math.sin((2 * Math.PI * 440 * i) / sampleRate) * 8000), true);
  return bytes;
}

/** A small AVI header: sniffed as video/x-msvideo, which no browser plays. */
export function fixtureAvi(length = 256): Uint8Array {
  const bytes = new Uint8Array(length);
  const view = new DataView(bytes.buffer);
  const text = (at: number, value: string) => {
    for (let i = 0; i < value.length; i++) bytes[at + i] = value.charCodeAt(i);
  };
  text(0, "RIFF");
  view.setUint32(4, length - 8, true);
  text(8, "AVI ");
  for (let i = 12; i < length; i++) bytes[i] = i % 251;
  return bytes;
}

/** Bytes as a data: URL, for the fixture media a browser plays without a network request. */
export function mediaDataUrl(bytes: Uint8Array, contentType: string): string {
  let binary = "";
  const step = 0x8000;
  for (let i = 0; i < bytes.length; i += step) binary += String.fromCharCode(...bytes.subarray(i, i + step));
  return `data:${contentType};base64,${btoa(binary)}`;
}

/** The fixture media type a demo serves for a stored media type: any video as WebM, any audio as WAV, or null. */
export function fixturePlayableType(mediaType: string): string | null {
  if (mediaType === "video/x-msvideo") return "video/x-msvideo";
  if (mediaType.startsWith("video/")) return "video/webm";
  if (mediaType.startsWith("audio/")) return "audio/wav";
  return null;
}

/** A fixture's media as a data: URL for its media type, or null for a kind with no fixture bytes. */
export function fixtureMediaDataUrl(mediaType: string): string | null {
  switch (mediaType) {
    case "video/webm":
      return mediaDataUrl(fixtureWebm(), "video/webm");
    case "audio/wav":
      return mediaDataUrl(fixtureWav(), "audio/wav");
    case "video/x-msvideo":
      return mediaDataUrl(fixtureAvi(), "video/x-msvideo");
    default:
      return null;
  }
}

/** The bytes ranged as a media element asks: full 200, 206 with Content-Range, or 416 past the end. */
export function mediaAnswer(bytes: Uint8Array, contentType: string, range: string | null | undefined, filename?: string | null): Answer {
  const length = bytes.length;
  const headers: { [name: string]: string } = {
    "content-type": contentType,
    "accept-ranges": "bytes",
    "cache-control": "private, max-age=3600",
    ...(filename ? { "content-disposition": `inline; filename="${filename}"` } : {}),
  };
  const match = range === null || range === undefined ? null : /^bytes=(\d*)-(\d*)$/.exec(range.trim());
  if (range !== null && range !== undefined && match === null) {
    return { status: 200, bytes, headers: { ...headers, "content-length": String(length) } };
  }
  if (match !== null) {
    const from = match[1] ?? "";
    const to = match[2] ?? "";
    let start: number;
    let end: number;
    if (from === "" && to === "") {
      return { status: 200, bytes, headers: { ...headers, "content-length": String(length) } };
    } else if (from === "") {
      const suffix = Number(to);
      start = Math.max(0, length - suffix);
      end = length - 1;
    } else {
      start = Number(from);
      end = to === "" ? length - 1 : Math.min(Number(to), length - 1);
    }
    if (!Number.isFinite(start) || !Number.isFinite(end) || start < 0 || start >= length || end < start) {
      return { status: 416, bytes: new Uint8Array(), headers: { ...headers, "content-range": `bytes */${length}` } };
    }
    const slice = bytes.subarray(start, end + 1);
    return { status: 206, bytes: slice, headers: { ...headers, "content-length": String(slice.length), "content-range": `bytes ${start}-${end}/${length}` } };
  }
  return { status: 200, bytes, headers: { ...headers, "content-length": String(length) } };
}

// The media library: the library's images and a PDF, with thumbnails drawn as SVG (no files needed).

const svg = (sky: string, ground: string, shapes: string): string =>
  `<svg xmlns="http://www.w3.org/2000/svg" width="1600" height="1067" viewBox="0 0 640 427"><rect width="640" height="427" fill="${sky}"/><rect y="280" width="640" height="147" fill="${ground}"/>${shapes}</svg>`;

/** Thumbnails by file fingerprint. */
export const pictures: { [sha: string]: string } = {
  // The library's assets (assetRows), drawn after the photos the demonstration shows for them (demo/public/photos).
  ["a1".repeat(32)]: svg("#b9ccd0", "#6f6248", '<path d="M0 300 210 190l130-80 90 50 90-40 120 40v140z" fill="#5a5148"/><path d="M210 190l130-80 90 50 90-40 120 40v50l-110-20-70 20-80-30-60 40z" fill="#f4f6f9"/><g fill="#eef3f4"><circle cx="150" cy="70" r="34"/><circle cx="190" cy="80" r="26"/></g>'),
  ["a2".repeat(32)]: svg("#2c3448", "#232a3b", '<g fill="#c99a6b"><rect x="190" y="110" width="90" height="230" rx="45"/><rect x="290" y="90" width="90" height="250" rx="45"/><rect x="390" y="130" width="90" height="210" rx="45"/></g><path d="M150 270h370l-40 120H190z" fill="#8a6234"/>'),
  ["a3".repeat(32)]: svg("#2b2726", "#a9a29a", '<g fill="#efe6ea"><circle cx="270" cy="210" r="70"/><rect x="260" y="100" width="20" height="60"/><circle cx="400" cy="220" r="60"/><rect x="391" y="120" width="18" height="60"/></g><path d="M170 230h330l-50 120H220z" fill="#43474d"/><path d="M120 200l70 40" stroke="#5f7f4f" stroke-width="10"/>'),
  ["a4".repeat(32)]: svg("#2a1a10", "#4a2f1a", '<g fill="#f8e7b8"><circle cx="220" cy="120" r="34"/><circle cx="460" cy="110" r="26"/></g><rect x="110" y="230" width="420" height="24" fill="#a5753f"/><g fill="#7a5229"><rect x="140" y="254" width="24" height="110"/><rect x="476" y="254" width="24" height="110"/></g>'),
  // What a host with a thumbnailer answers for the document and the video.
  ["a5".repeat(32)]: svg("#ffffff", "#ffffff", '<g fill="#3f3b6c"><rect x="60" y="40" width="300" height="34"/></g><g fill="#c9c8d8"><rect x="60" y="100" width="520" height="12"/><rect x="60" y="126" width="500" height="12"/><rect x="60" y="152" width="430" height="12"/></g><rect x="60" y="190" width="520" height="170" fill="#e6b85c"/>'),
  ["a6".repeat(32)]: svg("#3a4a5c", "#8b6a4a", '<g fill="#d9c7a6"><rect x="80" y="80" width="120" height="200"/><rect x="230" y="80" width="120" height="200"/><rect x="380" y="80" width="120" height="200"/></g>'),
  // Two trees, for stories with images of their own.
  ["c1".repeat(32)]: svg("#cfe6f2", "#8fbf98", '<g fill="#6d5443"><rect x="128" y="220" width="14" height="80"/><rect x="318" y="210" width="16" height="90"/></g><g fill="#f2c9d0"><circle cx="135" cy="190" r="70"/><circle cx="326" cy="170" r="84"/></g>'),
  ["c2".repeat(32)]: svg("#dfe9e3", "#a7c4a0", '<g fill="#7a5c3e"><rect x="300" y="160" width="40" height="130"/></g><g fill="#4f8a4b"><circle cx="320" cy="140" r="90"/></g>'),
};

const assetFile = (sha: string, name: string, mediaType: string, extra: { [key: string]: Json } = {}): Json => ({ sha256: sha, name, mediaType, size: 245_760, width: 1600, height: 1067, focalPoint: null, ...extra });

const assetRow = (id: string, title: string | null, type: string, asset: Json, minutes: number, extra: { [key: string]: Json } = {}): Json => ({
  id,
  type,
  locale: null,
  title,
  status: "published",
  site: null,
  url: null,
  locales: [],
  parent: null,
  updatedAt: ago(minutes),
  lastEdit: { by: people.nora, at: ago(minutes) },
  asset,
  ...extra,
});

export const assetIds = {
  blossom: "0195f3b0-0000-7000-8000-0000000003a1",
  readingRoom: "0195f3b0-0000-7000-8000-0000000003a2",
  childrensCorner: "0195f3b0-0000-7000-8000-0000000003a3",
  courtyard: "0195f3b0-0000-7000-8000-0000000003a4",
  programme: "0195f3b0-0000-7000-8000-0000000003a5",
  video: "0195f3b0-0000-7000-8000-0000000003a6",
  audio: "0195f3b0-0000-7000-8000-0000000003a7",
  oldBanner: "0195f3b0-0000-7000-8000-0000000003a9",
} as const;

/** The library's assets as entries.find lists them. */
export function assetRows(): Json[] {
  return [
    assetRow(assetIds.blossom, "Snow on a mountain ridge under moving clouds", "image", assetFile("a1".repeat(32), "lake.jpg", "image/jpeg", { focalPoint: { x: 0.5, y: 0.55 }, width: 1400, height: 934, size: 81_711 }), 12),
    assetRow(assetIds.readingRoom, "Flour-dusted loaves in a basket", "image", assetFile("a2".repeat(32), "loaf.jpg", "image/jpeg", { width: 1400, height: 934, size: 78_084 }), 90),
    assetRow(assetIds.childrensCorner, "Garlic bulbs and rosemary in a metal bowl", "image", assetFile("a3".repeat(32), "garlic.jpg", "image/jpeg", { width: 1400, height: 934, size: 153_218 }), 60 * 5, { status: "changed" }),
    assetRow(assetIds.courtyard, "A cluttered workshop lit by two lamps", "image", assetFile("a4".repeat(32), "chisel.jpg", "image/jpeg", { width: 1400, height: 934, size: 119_947 }), 30, { status: "unpublished", lastEdit: { by: people.claude, at: ago(30) } }),
    assetRow(assetIds.programme, "Spring program", "document", assetFile("a5".repeat(32), "spring-program.pdf", "application/pdf", { width: null, height: null, size: 1_204_224 }), 60 * 30, { visibility: ["members"] }),
    assetRow(assetIds.video, "Reading room tour", "video", assetFile("a6".repeat(32), "reading-room-tour.webm", "video/webm", { width: 64, height: 36, size: fixtureWebm().length }), 45),
    assetRow(assetIds.audio, "Interview at the kitchen table", "audio", assetFile("a7".repeat(32), "interview.wav", "audio/wav", { width: null, height: null, size: fixtureWav().length }), 75),
  ];
}

/** The library's manifest with a document type beside the image (the asset type filter shows). */
export const assetManifest: Json = {
  ...(manifest as { [key: string]: Json }),
  types: [
    ...((manifest as { types: Json[] }).types.filter((t) => (t as { key: string }).key !== "image")),
    { key: "image", kind: "asset", name: "Image", label: "Image", assetKind: "image", titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alt text", nullable: true }, { key: "decorative", kind: "boolean", label: "Decorative" }, { key: "blob", kind: "blob", required: true }] },
    { key: "video", kind: "asset", name: "Video", label: "Video", assetKind: "video", titleField: "title", fields: [{ key: "title", kind: "text", label: "Title", nullable: true }, { key: "blob", kind: "blob", label: "File", required: true }] },
    { key: "audio", kind: "asset", name: "Audio", label: "Audio", assetKind: "audio", titleField: "title", fields: [{ key: "title", kind: "text", label: "Title", nullable: true }, { key: "blob", kind: "blob", label: "File", required: true }] },
    { key: "document", kind: "asset", name: "Document", label: "Document", assetKind: "file", titleField: "title", fields: [{ key: "title", kind: "text", label: "Title", nullable: true }, { key: "blob", kind: "blob", label: "File", required: true }] },
  ],
  labels: { nb: { ...((manifest as { labels: { nb: { [key: string]: Json } } }).labels.nb), document: "Dokument", video: "Video", audio: "Lyd", "image.alt": "Alternativ tekst", "image.decorative": "Dekorativt bilde" } },
};

export interface AssetOptions {
  /** No assets yet. */
  empty?: boolean;
  /** The deleted filter's answer. */
  deleted?: boolean;
}

const assetOperations = [...operations, "preview.createToken", "entries.update", "entries.whereUsed", "uploads.create", "uploads.file", "uploads.link", "drafts.lease", "drafts.releaseLease", ...liveOperations, "drafts.checkpoint", "entries.versions", "entries.events"];

/** A player asset's blob and the form fields its entry answers with. */
const playerAsset = (sha: string, name: string, mediaType: string, extra: { [key: string]: Json } = {}): Json => assetFile(sha, name, mediaType, extra);

/** The library's host with its media library, an image's form (Snow on a mountain ridge under moving clouds) and where it is used. */
export function assetHost(options: AssetOptions = {}): Handler {
  const library = libraryHost();
  return (call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    if (path === `${BASE}/access`) return ok(accessOf({ operations: assetOperations }));
    if (path === `${BASE}/schema`) return ok({ hash: "h", applied: true, appliedHash: "h", manifest: assetManifest });
    if (path === `${BASE}/entries` && call.method === "GET") {
      if (options.empty) return ok({ items: [], next: null });
      if (url.searchParams.get("deleted") === "true" || options.deleted)
        return ok({ items: [assetRow(assetIds.oldBanner, "Winter exhibition banner", "image", assetFile("a1".repeat(32), "winter-banner.jpg", "image/jpeg"), 60 * 24 * 9, { deleted: true, status: "unpublished" })], next: null });
      const q = (url.searchParams.get("q") ?? "").toLowerCase();
      return ok({ items: assetRows().filter((r) => hasWords((r as { title: string | null }).title, q)), next: "cursor-2" });
    }
    if (path.startsWith(`${BASE}/uploads/`) && path.endsWith("/file")) {
      const picture = pictures[path.split("/")[5] ?? ""];
      return picture ? { status: 200, headers: { "content-type": "image/svg+xml" }, body: picture } : { status: 404, body: { code: "not_found", status: 404, title: "Not found", reason: "blob" } };
    }
    if (path.startsWith(`${BASE}/uploads/`) && path.endsWith("/link")) {
      const sha = path.split("/")[5] ?? "";
      const fixture = sha === "a6".repeat(32) ? "video/webm" : sha === "a7".repeat(32) ? "audio/wav" : sha === "a8".repeat(32) ? "video/x-msvideo" : null;
      const media = fixture === null ? null : fixtureMediaDataUrl(fixture);
      return ok({ url: media ?? `${BASE}/uploads/${sha}/content?access=4102444800~fixture`, expiresAt: "2100-01-01T00:00:00Z" });
    }
    if (path.startsWith(`${BASE}/uploads/`) && path.endsWith("/content")) {
      const sha = path.split("/")[5] ?? "";
      if (sha === "a6".repeat(32)) return mediaAnswer(fixtureWebm(), "video/webm", call.range, "reading-room-tour.webm");
      if (sha === "a7".repeat(32)) return mediaAnswer(fixtureWav(), "audio/wav", call.range, "interview.wav");
      if (sha === "a8".repeat(32)) return mediaAnswer(fixtureAvi(), "video/x-msvideo", call.range, "archive-clip.avi");
      return { status: 404, body: { code: "not_found", status: 404, title: "Not found", reason: "blob" } };
    }
    if (path === `${BASE}/entries/${assetIds.video}` && call.method === "GET")
      return ok({ id: assetIds.video, type: "video", locale: null, sys: { site: null, version: null, revision: 1, status: "published", title: "Reading room tour", url: null, locales: [], createdAt: ago(60 * 24 * 20), updatedAt: ago(45), publishedAt: ago(60 * 24 * 2), firstPublishedAt: ago(60 * 24 * 20), parent: null, leases: [] }, fields: { title: "Reading room tour", blob: playerAsset("a6".repeat(32), "reading-room-tour.webm", "video/webm", { width: 64, height: 36, size: fixtureWebm().length }) } });
    if (path === `${BASE}/entries/${assetIds.audio}` && call.method === "GET")
      return ok({ id: assetIds.audio, type: "audio", locale: null, sys: { site: null, version: null, revision: 1, status: "published", title: "Interview at the kitchen table", url: null, locales: [], createdAt: ago(60 * 24 * 20), updatedAt: ago(75), publishedAt: ago(60 * 24 * 2), firstPublishedAt: ago(60 * 24 * 20), parent: null, leases: [] }, fields: { title: "Interview at the kitchen table", blob: playerAsset("a7".repeat(32), "interview.wav", "audio/wav", { width: null, height: null, size: fixtureWav().length }) } });
    if (path.startsWith(`${BASE}/entries/${assetIds.video}/`) || path.startsWith(`${BASE}/entries/${assetIds.audio}/`)) {
      const id = path.includes(assetIds.video) ? assetIds.video : assetIds.audio;
      if (path.endsWith("/leases")) return ok({ entry: id, locale: null, changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 });
      if (path.endsWith("/leases/release")) return ok({ released: true });
      if (path.endsWith("/events") || path.endsWith("/versions") || path.endsWith("/references") || path.endsWith("/drafts")) return ok({ items: [], next: null });
    }
    if (path === `${BASE}/entries/${assetIds.blossom}` && call.method === "GET")
      return ok({
        id: assetIds.blossom,
        type: "image",
        locale: null,
        sys: { site: null, version: null, revision: 3, status: "published", title: "Snow on a mountain ridge under moving clouds", url: null, locales: [], createdAt: ago(60 * 24 * 40), updatedAt: ago(12), publishedAt: ago(60 * 24 * 2), firstPublishedAt: ago(60 * 24 * 40), parent: null, leases: [] },
        fields: { alt: "Snow on a mountain ridge under moving clouds", decorative: false, blob: assetFile("a1".repeat(32), "lake.jpg", "image/jpeg", { focalPoint: { x: 0.5, y: 0.55 }, width: 1400, height: 934, size: 81_711 }) },
      });
    if (path === `${BASE}/preview-tokens`) return { status: 201, body: previewToken() };
    if (path === `${BASE}/entries/${assetIds.blossom}/leases`) return ok(leaseAnswer(assetIds.blossom, call));
    if (path.endsWith("/leases/release")) return ok(leaseAnswer(path.split("/")[5] ?? "", call));
    if (path === `${BASE}/entries/${assetIds.blossom}/versions` || path === `${BASE}/entries/${assetIds.blossom}/events`) return ok({ items: [], next: null });
    if (path === `${BASE}/entries/${assetIds.blossom}/references`) {
      const use = (from: string, type: string, title: string, fieldPath: string, status: Status): Json => ({
        from: { id: from, type, sys: { title, url: null } },
        to: { id: assetIds.blossom, type: "image", sys: { title: "Snow on a mountain ridge under moving clouds", url: null } },
        locale: "en",
        path: fieldPath,
        kind: "asset",
        required: false,
        published: status !== "unpublished",
        draft: status !== "published",
        summary: { id: from, type, locale: "en", title, status, site: "main", url: `https://library.example.com/${title.toLowerCase().replace(/[^a-z]+/g, "-")}`, locales: ["en", "nb"], parent: ids.home, updatedAt: ago(60) },
      });
      return ok({ items: [use(ids.gardenTalk, "eventPage", "Garden talk in April", "image", "changed"), use(ids.home, "landingPage", "Home", "hero.image", "published")], next: null });
    }
    return library(call);
  };
}

// People: the library's staff, one invited, one disabled; the roles configuration defines.

const person = (id: string, name: string | null, extra: { [key: string]: Json } = {}): Json => ({
  id,
  email: id,
  name,
  state: "active",
  roles: [],
  signIn: { passkeys: 1, password: false, providers: [] },
  createdAt: ago(60 * 24 * 90),
  lastSignInAt: ago(60 * 3),
  invitedAt: ago(60 * 24 * 90),
  disabledAt: null,
  ...extra,
});

export function peopleRows(): Json[] {
  return [
    person(people.ola.id, people.ola.name, { roles: [{ role: "admin", source: "configuration" }], signIn: { passkeys: 2, password: false, providers: [] }, lastSignInAt: ago(5) }),
    person(people.nora.id, people.nora.name, { roles: [{ role: "editor", source: "assigned" }, { role: "reviewer", source: "assigned" }], signIn: { passkeys: 1, password: false, providers: ["https://login.example.com"], providerNames: ["login.example.com"] } }),
    person(people.kari.id, people.kari.name, { roles: [{ role: "editor", source: "provider:corp", sourceName: "login.example.com" }], signIn: { passkeys: 0, password: false, providers: ["https://login.example.com"], providerNames: ["login.example.com"] }, lastSignInAt: ago(60 * 26) }),
    person("ingrid.berg@example.com", "Ingrid Berg", { state: "invited", roles: [{ role: "author", source: "assigned", limits: { site: "main", subtree: ids.news, types: null, locales: null, ownOnly: false } }], signIn: { passkeys: 0, password: false, providers: [] }, lastSignInAt: null, invitationExpiresAt: inHours(24 * 6) }),
    person("per.hansen@example.com", "Per Hansen", { state: "disabled", roles: [{ role: "author", source: "assigned" }], disabledAt: ago(60 * 24 * 12), lastSignInAt: ago(60 * 24 * 30) }),
  ];
}

const roleList: Json = {
  items: [
    { name: "admin", permissions: ["*"], source: "builtIn" },
    { name: "editor", permissions: ["content.read", "content.write", "content.publish"], source: "builtIn" },
    { name: "reviewer", permissions: ["content.read", "changesets.approve"], source: "configuration" },
    { name: "author", permissions: ["content.read", "content.write"], source: "builtIn" },
    { name: "viewer", permissions: ["content.read"], source: "builtIn" },
  ],
};

export interface PeopleOptions {
  empty?: boolean;
  /** Setting roles is refused: Ola would take roles.manage from himself. */
  refuseOwn?: boolean;
  /** The session hasn't stepped up: what gives or changes access, and a deletion, is refused with stepUpRequired. */
  needsStepUp?: boolean;
  /** The host has no email sender: invitations and recovery links by email fail with emailUnavailable. */
  noEmail?: boolean;
  /** The person may see everyone's connected apps too (tokens.manage). */
  connections?: boolean;
}

const peopleOperations = [...operations, "users.list", "users.get", "users.invite", "users.recover", "users.setRoles", "users.disable", "users.enable", "users.delete", "users.revokeInvitation", "roles.list"];

/** A link handed back (delivery=link): a dry run answers with its confirm token and no link, the real call with the link. */
function handedLinkAnswer(dry: boolean, kind: "invitation" | "recovery", body: { [key: string]: Json }): Answer {
  const expiresAt = inHours(24);
  if (dry) return { status: 200, headers: { "aronia-confirm-token": `ct_${kind}` }, body: { ...body, sentTo: null, expiresAt, link: null } };
  const link = `https://cms.example.com/auth/${kind}?token=${kind === "invitation" ? "inv" : "rec"}_9fK2xQ7mLp4TzWb8RcVd3Hs6`;
  return { status: kind === "invitation" ? 201 : 200, body: { ...body, sentTo: null, expiresAt, link } };
}

export function peopleHost(options: PeopleOptions = {}): Handler {
  const library = libraryHost();
  return (call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    const dry = url.searchParams.get("dryRun") === "true";
    if (path === `${BASE}/access`) return ok(accessOf({ operations: peopleOperations, permissions: ["content.read", "content.write", "users.manage", "roles.manage", "changesets.approve", ...(options.connections ? ["tokens.manage"] : [])] }));
    if (path === `${BASE}/connections`) return ok(everyonesConnections());
    if (path === `${BASE}/roles`) return ok(roleList);
    if (path === `${BASE}/users` && call.method === "GET") {
      if (options.empty) return ok({ items: [], next: null });
      const q = (url.searchParams.get("q") ?? "").toLowerCase();
      const state = url.searchParams.get("state");
      return ok({ items: peopleRows().filter((p) => (q === "" || JSON.stringify(p).toLowerCase().includes(q)) && (state === null || (p as { state: string }).state === state)), next: null });
    }
    if (path.startsWith(`${BASE}/users/`) && call.method === "GET") {
      const id = decodeURIComponent(path.slice(`${BASE}/users/`.length));
      const found = peopleRows().find((p) => (p as { id: string }).id === id);
      return found ? ok(found) : problemOf(404, "not_found", "userNotFound", `There is no user '${id}'.`, "List the users.");
    }
    if (options.needsStepUp && path.startsWith(`${BASE}/users`) && call.method !== "GET" && !/\/(disable|invitation\/revoke)$/.test(path))
      return problemOf(403, "refused", "stepUpRequired", "Changing someone's access from a session needs a step-up.", "Confirm it's you, then try again.", { stepUp: "/auth/step-up?return=%2Fadmin%2Fpeople" });
    if (path.endsWith("/roles") && path.startsWith(`${BASE}/users/`) && options.refuseOwn)
      return problemOf(409, "refused", "ownUser", "You can't take roles.manage from yourself.", "Ask another administrator.");
    if (path.endsWith("/disable")) return dry ? { status: 200, headers: { "aronia-confirm-token": "ct_disable" }, body: { user: peopleRows()[1] ?? null, sessions: 2, tokens: 1, connections: 1 } } : ok({ user: peopleRows()[1] ?? null, sessions: 2, tokens: 1, connections: 1 });
    if (path.endsWith("/delete")) return { status: 200, headers: { "aronia-confirm-token": "ct_delete" }, body: { user: peopleRows()[4] ?? null } };
    const body = (call.body ?? {}) as { [key: string]: Json };
    const byLink = body["delivery"] === "link";
    const emailUnavailable = problemOf(503, "unavailable", "emailUnavailable", "No email sender is configured on this host.", "Get a link to share instead (delivery=link).");
    if (path === `${BASE}/users` && call.method === "POST") {
      const email = typeof body["email"] === "string" ? body["email"] : "someone@example.com";
      const invited = person(email, typeof body["name"] === "string" ? body["name"] : null, { state: "invited", lastSignInAt: null, signIn: { passkeys: 0, password: false, providers: [] }, invitationExpiresAt: inHours(24 * 7) });
      if (byLink) return handedLinkAnswer(dry, "invitation", { user: invited });
      if (options.noEmail) return emailUnavailable;
      return { status: 201, body: { user: invited, sentTo: email, expiresAt: inHours(24 * 7), link: null } };
    }
    if (path.endsWith("/recover") && call.method === "POST") {
      const user = peopleRows()[1] ?? null;
      if (byLink) return handedLinkAnswer(dry, "recovery", { user });
      if (options.noEmail) return emailUnavailable;
      return ok({ user, sentTo: people.nora.id, expiresAt: inHours(1), link: null });
    }
    return library(call);
  };
}

// Settings: Ola's passkeys and his connections (Claude, the CLI).

export function passkeyList(count = 2): Json {
  const items: Json[] = [
    { id: "q83vEjRWeJA", name: "Work laptop", createdAt: ago(60 * 24 * 60), lastUsedAt: ago(5), backedUp: true, transports: ["internal", "hybrid"], current: true },
    { id: "Zm9vYmFyMTI", name: "Phone", createdAt: ago(60 * 24 * 20), lastUsedAt: ago(60 * 24 * 3), backedUp: true, transports: ["hybrid"] },
    { id: "a2V5MzQ1Njc", name: "Security key", createdAt: ago(60 * 24 * 10), lastUsedAt: null, backedUp: false, transports: ["usb"] },
  ];
  return { items: items.slice(0, count), signIn: { passkeys: count, password: false, providers: [] } };
}

export function connectionList(): Json {
  const c = (id: string, clientId: string, client: string, kind: string, scopes: string[], audience: string | null, lastUsed: number | null, user = people.ola.id): Json => ({
    id,
    user,
    clientId,
    client,
    kind,
    scopes,
    audience,
    createdAt: ago(60 * 24 * 14),
    expiresAt: inHours(24 * 16),
    revokedAt: null,
    lastUsedAt: lastUsed === null ? null : ago(lastUsed),
  });
  return {
    items: [
      c("c1", "https://claude.example.com/oauth/client.json", "Claude", "metadata", ["content:read", "content:write"], "mcp", 12),
      c("c2", "aronia-cli", "Aronia CLI", "cli", ["content:read", "content:write", "content:publish", "admin"], null, 60 * 24),
      c("c3", "dcr_7f3a", "Newsletter importer", "dynamic", ["content:read"], null, null),
    ],
    next: null,
  };
}

/** Everyone's: Ola's, and Claude for Kari. */
function everyonesConnections(): Json {
  const { items } = connectionList() as { items: { [key: string]: Json }[] };
  return { items: [...items, { ...items[0], id: "c4", user: people.kari.id }], next: null };
}

export interface SettingsOptions {
  /** Roles from an identity provider: they count for connections now, or not until the next sign-in through it. */
  providerRoles?: "count" | "lapsed" | "removed";
  /** They don't count in this session either: it was started another way. */
  signInAgain?: boolean;
  /** Ola has chosen Norwegian. */
  language?: "en" | "nb" | null;
  /** An actor without a stored user (the local developer): the language can't be saved. */
  noUser?: boolean;
  passkeys?: number;
  noConnections?: boolean;
  /** A second site (events, without a preview address), with no origin configured when `noEventsOrigin`. */
  twoSites?: boolean;
  noEventsOrigin?: boolean;
  /** A third site with each locale on its own host. */
  hostPerLocale?: boolean;
}

/** access.mine's roles from an identity provider, confirmed at the last sign-in through it. */
function providerRoles(lapsed: boolean, removed: boolean): Json {
  return { ...(removed ? { removed } : {}), provider: "Example SSO", roles: ["editor"], confirmedAt: lapsed ? "2026-08-20T08:00:00Z" : "2026-09-01T08:00:00Z", countsUntil: lapsed ? "2026-08-27T08:00:00Z" : "2026-09-08T08:00:00Z", lapsed };
}

export function settingsHost(options: SettingsOptions = {}): Handler {
  const library = libraryHost({
    ...(options.twoSites ? { twoSites: true } : {}),
    ...(options.noEventsOrigin ? { noEventsOrigin: true } : {}),
    ...(options.hostPerLocale ? { hostPerLocale: true } : {}),
  });
  return async (call: Call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    // The library's preview address as the host derives it from its origin (Settings → Sites shows it).
    if (path === `${BASE}/sites`) {
      const answer = (await library(call)) as { status: number; body: { items: { [key: string]: Json }[] } };
      const items = answer.body.items.map((site) => (site["id"] === "main" ? { ...site, preview: "https://library.example.com/__aronia/preview?path=/#token={token}" } : site));
      return ok({ items });
    }
    if (path === `${BASE}/access`)
      return ok(accessOf({ operations: [...operations, "users.setPreferences", "passkeys.list", "passkeys.delete", "passkeys.beginRegistration", "passkeys.register", "connections.list", "connections.revoke"], preferences: options.noUser ? null : { language: options.language ?? null }, ...(options.providerRoles ? { providerRoles: [providerRoles(options.providerRoles !== "count", options.providerRoles === "removed")] } : {}), ...(options.signInAgain ? { signInAgain: [{ provider: "Example SSO", ...(options.providerRoles === "removed" ? { removed: true } : {}) }] } : {}) }));
    if (path === `${BASE}/passkeys`) return ok(passkeyList(options.passkeys ?? 2));
    if (path === `${BASE}/connections`) return ok(options.noConnections ? { items: [], next: null } : connectionList());
    return library(call);
  };
}

// A schema plan waiting for approval: a field added, one renamed, an old one pruned (destructive).

export const planHash = "9f2c4e1ab37d5c08e6f1a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f7";

export function schemaHost(options: { approved?: boolean; upToDate?: boolean } = {}): Handler {
  const library = libraryHost();
  return (call: Call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/access`) return ok(accessOf({ operations: [...operations, "schema.plan", "schema.approve"] }));
    if (path === `${BASE}/schema/plan`)
      return ok({
        upToDate: options.upToDate ?? false,
        planHash,
        approved: options.approved ?? false,
        approvalPath: `/admin/schema/plans/${planHash}`,
        plan: {
          fromHash: "41d0aa",
          toHash: "7be912",
          canApply: true,
          hasDestructive: true,
          consumerSafe: false,
          steps: options.upToDate
            ? []
            : [
                { kind: "addField", type: "eventPage", field: "audience", description: "Add the field audience to Event (optional, no default).", consumerSafe: true, expandCompatible: true, affectedCount: 0 },
                { kind: "rename", type: "eventPage", field: "place", from: "venue", description: "Rename Event's field venue to place.", consumerSafe: false, actions: [{ kind: "rebuildDocuments", type: "eventPage", perEntry: true }], affected: [ids.gardenTalk], affectedCount: 14 },
                { kind: "prune", type: "newsStory", field: "legacyTeaser", description: "Remove the field legacyTeaser from News story and its stored values.", consumerSafe: true, destructive: true, actions: [{ kind: "pruneField", type: "newsStory", field: "legacyTeaser" }], affectedCount: 37 },
              ],
        },
      });
    if (path === `${BASE}/schema/plan/approve`) return ok({ planHash, approved: true });
    return library(call);
  };
}

// System (M18-C): webhooks with their deliveries, jobs with runs, event handlers with parked events.

export interface SystemOptions {
  /** audit.ledger waits for another operation instead of failing, and a parked replay waited too. */
  waiting?: boolean;
  /** Which System permissions the actor holds (all four by default). */
  permissions?: readonly ("webhooks.manage" | "jobs.run" | "handlers.manage" | "audit.read")[];
  /** No webhooks, no handlers, no events. */
  empty?: boolean;
  /** A restored database: jobs and handlers held back. */
  restored?: boolean;
  /** The session hasn't stepped up: a destructive run is refused with stepUpRequired. */
  needsStepUp?: boolean;
  /** The receiver of "Send test" answers 500. */
  testFails?: boolean;
}

const systemOperations = [...operations, "webhooks.list", "webhooks.get", "webhooks.create", "webhooks.update", "webhooks.delete", "webhooks.test", "webhooks.deliveries", "webhooks.redeliver", "events.types", "events.list", "jobs.list", "jobs.get", "jobs.run", "jobs.getRun", "handlers.list", "handlers.failures", "handlers.replay", "handlers.skip", "handlers.forget"];

export const eventTypes: Json = {
  items: [
    ["entry.created", "audit", "draft", true, "Entry created", "Oppføring opprettet"],
    ["entry.draftSaved", "draft", "draft", true, "Draft saved", "Utkast lagret"],
    ["entry.published", "audit", "published", true, "Entry published", "Oppføring publisert"],
    ["entry.unpublished", "audit", "none", true, "Entry unpublished", "Oppføring avpublisert"],
    ["entry.deleted", "audit", "none", true, "Entry deleted", "Oppføring slettet"],
    ["changeset.created", "audit", "none", false, "Changeset created", "Endringssett opprettet"],
    ["changeset.published", "audit", "none", false, "Changeset published", "Endringssett publisert"],
    ["schema.planApproved", "audit", "none", false, "Schema plan approved", "Skjemaplan godkjent"],
    ["user.invited", "audit", "none", false, "Person invited", "Person invitert"],
    ["form.submitted", "audit", "none", false, "Form submitted", "Skjema sendt"],
  ].map(([name, retention, document, entry, en, nb]) => ({ name: name as string, retention: retention as string, document: document as string, entry: entry as boolean, label: { en: en as string, nb: nb as string } })),
};

const serviceActor = { kind: "service", id: "service:0195f3a2-6666-7000-8000-000000000001", client: "Search index", name: "Search index" };

/**
 * The System section's event log: a person's act, an agent's, a service's, one refusal and one draft event, then
 * enough draft saves to have a second page.
 */
export const eventLog: Json[] = [
  {
    id: "0195f3a2-4444-7000-8000-000000000001",
    type: "entry.published",
    retention: "audit",
    entry: ids.hours,
    changeset: null,
    actor: people.ola,
    at: ago(5),
    payload: { type: "landingPage", site: "main", parts: [{ locale: "en", version: "0195f3a2-5555-7000-8000-000000000001", number: 2, changedFields: ["title"] }], locales: ["en"], routes: [{ site: "main", locale: "en", path: "/opening-hours" }], moved: [] },
  },
  {
    id: "0195f3a2-4444-7000-8000-000000000002",
    type: "changeset.updated",
    retention: "audit",
    entry: null,
    changeset: changesets.april,
    actor: people.claude,
    at: ago(12),
    payload: { title: "April program", kind: "named", state: "open", version: 4 },
  },
  {
    id: "0195f3a2-4444-7000-8000-000000000003",
    type: "token.created",
    retention: "audit",
    entry: null,
    changeset: null,
    actor: serviceActor,
    at: ago(30),
    payload: { token: "0195f3a2-6666-7000-8000-000000000002", kind: "service", name: "Search index", user: null, client: null, scopes: ["content:read"], site: "main" },
  },
  {
    id: "0195f3a2-4444-7000-8000-000000000004",
    type: "operation.refused",
    retention: "audit",
    entry: ids.hours,
    changeset: null,
    actor: people.nora,
    at: ago(45),
    payload: { operation: "entries.update", reason: "missingPermission" },
  },
  {
    id: "0195f3a2-4444-7000-8000-000000000005",
    type: "entry.draftSaved",
    retention: "draft",
    entry: ids.about,
    changeset: changesets.claude,
    actor: people.claude,
    at: ago(60),
    payload: { locale: "en", revision: 3, changedFields: ["title"], fields: ["title"] },
  },
  {
    id: "0195f3a2-4444-7000-8000-000000000006",
    type: "gone.submitted",
    retention: "audit",
    entry: null,
    changeset: null,
    actor: people.ola,
    at: ago(90),
    payload: { note: "A type this host no longer knows" },
  },
  ...Array.from({ length: 16 }, (_, i) => ({
    id: `0195f3a2-4444-7000-8000-${String(100 + i).padStart(12, "0")}`,
    type: "entry.draftSaved",
    retention: "draft",
    entry: ids.about,
    changeset: null,
    actor: i % 2 === 0 ? people.ola : people.nora,
    at: ago(120 + i * 30),
    payload: { locale: "en", revision: i + 1, changedFields: ["title"], fields: ["title"] },
  })),
];

/** events.list's answer for a query string, over {@link eventLog}: the filters the admin uses, newest first, paged by offset. */
export function eventsAnswer(query: URLSearchParams): Json {
  const type = query.get("type");
  const actor = query.get("actor");
  const client = query.get("client");
  const entry = query.get("entry");
  const changeset = query.get("changeset");
  const since = query.get("since");
  const limit = Math.min(100, Math.max(1, Number(query.get("limit") ?? 20) || 20));
  const offset = Math.max(0, Number(query.get("cursor") ?? 0) || 0);
  const rows = eventLog.filter((raw) => {
    const e = raw as { [key: string]: Json };
    const kind = String(e["type"]);
    const who = e["actor"] as { [key: string]: Json };
    if (type && type !== "*" && !(kind === type || (type.endsWith(".*") && kind.startsWith(type.slice(0, -1))))) return false;
    if (actor && String(who["id"]) !== (actor === "me" ? people.ola.id : actor)) return false;
    if (client && who["client"] !== client) return false;
    if (entry && e["entry"] !== entry) return false;
    if (changeset && e["changeset"] !== changeset) return false;
    if (since && String(e["at"]) < since) return false;
    return true;
  });
  const items = rows.slice(offset, offset + limit);
  const next = offset + limit < rows.length ? String(offset + limit) : null;
  return { items, next };
}

const webhookBase = {
  sites: [] as string[],
  types: [] as string[],
  locales: [] as string[],
  headers: [] as string[],
  enabled: true,
  failures: 0,
  disabledReason: null,
  createdAt: ago(60 * 24 * 30),
  updatedAt: ago(60 * 24 * 2),
  include: null,
  where: null,
  select: null,
  reader: null,
  documentWarning: null,
  documentWarningAt: null,
  failingSince: null,
};

export const webhooks = {
  search: { ...webhookBase, id: "0195f3a2-0000-7000-8000-000000000001", name: "search-index", kind: "events", source: "api", url: "https://search.example.com/hooks/aronia", events: ["entry.published", "entry.unpublished"], types: ["article"], include: "document", where: { category: "news" }, select: "title,summary", reader: { kind: "user", id: "ola@example.com", client: ADMIN_CLIENT } },
  frontend: { ...webhookBase, id: "0195f3a2-0000-7000-8000-000000000002", name: "front-end", kind: "revalidate", source: "config", url: "https://www.example.com/api/revalidate", events: ["*"], headers: ["X-Api-Key"] },
  slack: { ...webhookBase, id: "0195f3a2-0000-7000-8000-000000000003", name: "chat-notices", kind: "events", source: "api", url: "https://chat.example.com/hooks/T0001", events: ["changeset.*"], headers: ["X-Channel-Key"], failures: 4, failingSince: ago(90) },
  old: { ...webhookBase, id: "0195f3a2-0000-7000-8000-000000000004", name: "old-archive", kind: "events", source: "api", url: "https://archive.example.org/in", events: ["*"], enabled: false, failures: 20, disabledReason: "Disabled after 20 failed deliveries in a row (the last: HTTP 410)." },
  legacy: { ...webhookBase, id: "0195f3a2-0000-7000-8000-000000000005", name: "old-form-hook", kind: "events", source: "api", url: "https://forms.example.org/hooks/aronia", events: ["gone.submitted"] },
} satisfies { [name: string]: Json };

/** A webhook as `webhooks.update` leaves it, or its refusal to take the headers along to another server. */
export function updatedWebhook(hook: { [key: string]: Json }, body: { [key: string]: Json }): Answer {
  const names = Array.isArray(hook["headers"]) ? hook["headers"] : [];
  const given = body["headers"];
  const origin = (url: Json | undefined) => (typeof url === "string" && URL.canParse(url) ? new URL(url).origin : null);
  if (names.length > 0 && !given && typeof body["url"] === "string" && origin(body["url"]) !== origin(hook["url"]))
    return problemOf(400, "bad_input", "badInput", `The webhook's headers (${names.join(", ")}) were given for ${origin(hook["url"]) ?? ""}, and the new URL is on another server.`, "Send headers again with the values the new receiver takes, or headers: {} for none.", { errors: [{ pointer: "/headers", code: "badInput", message: "needed with the new URL" }] });
  return ok({ ...hook, ...body, headers: given && typeof given === "object" ? Object.keys(given) : names });
}

export function deliveryList(webhook: string): Json {
  const d = (n: number, type: string, state: string, attempts: number, status: number | null, error: string | null, response: string | null, minutes: number): Json => ({
    id: `0195f3a2-1111-7000-8000-00000000000${n}`,
    webhook,
    messageId: `msg_0195f3a2${n}5b1c7d2e8f3a4b5c6d7e8f9${n}_en`,
    type,
    state,
    attempts,
    nextAttemptAt: state === "pending" ? inHours(0.1) : null,
    lastStatus: status,
    lastError: error,
    lastResponse: response,
    createdAt: ago(minutes),
    deliveredAt: state === "succeeded" ? ago(minutes) : null,
  });
  return {
    items: [
      d(1, "entry.published", "succeeded", 1, 200, null, '{"ok":true}', 4),
      d(2, "entry.published", "pending", 2, 503, null, "Service Unavailable", 12),
      d(3, "entry.unpublished", "dead", 8, null, "Connection refused (search.example.com:443)", null, 60 * 26),
    ],
  };
}

export const jobs = {
  prune: { name: "versions.prune", schedule: "0 3 * * *", description: "Removes old versions and checkpoints past the history's limits.", destructive: true, timeoutSeconds: 600, nextRunAt: inHours(9), inputSchema: null, inputRequired: false },
  retention: { name: "retention.expired", schedule: "*/15 * * * *", description: "Removes expired tokens, sessions and finished runs.", destructive: false, timeoutSeconds: 300, nextRunAt: inHours(0.2), inputSchema: null, inputRequired: false },
  report: {
    name: "demo.report",
    schedule: null,
    description: "Writes a short report of the newest articles.",
    destructive: false,
    timeoutSeconds: 60,
    nextRunAt: null,
    inputSchema: { type: "object", properties: { title: { type: "string" }, count: { type: ["integer", "null"] } }, required: ["title"] },
    inputRequired: true,
  },
} satisfies { [name: string]: Json };

function runOf(job: string, n: number, state: string, minutes: number, extra: { [key: string]: Json } = {}): Json {
  return {
    id: `0195f3a2-2222-7000-8000-00000000000${n}`,
    job,
    trigger: "manual",
    state,
    attempts: 1,
    actor: { kind: "user", id: "ola@example.com", client: ADMIN_CLIENT },
    createdAt: ago(minutes),
    startedAt: state === "queued" ? null : ago(minutes),
    finishedAt: state === "succeeded" || state === "failed" ? ago(minutes - 0.5) : null,
    result: null,
    error: null,
    input: null,
    key: null,
    concurrencyKey: job,
    notBefore: ago(minutes),
    ...extra,
  };
}

function jobRow(job: { [key: string]: Json }, lastRun: Json): Json {
  return { ...job, lastRun };
}

export const handlers = {
  mirror: {
    name: "search.mirror",
    declared: true,
    description: "Mirrors published articles into the search service.",
    events: ["entry.published", "entry.unpublished"],
    sites: [],
    types: ["article"],
    kinds: ["page"],
    locales: [],
    onFailure: "park",
    startAt: "now",
    maxAttempts: 5,
    timeoutSeconds: 30,
    runsWhenRestored: false,
    includeOwnEvents: false,
    cursor: "981.2",
    cursorUpdatedAt: ago(1),
    pending: 0,
    oldestPendingAt: null,
    parked: 2,
    retrying: 0,
    replaying: 0,
    waitingOn: null,
  },
  ledger: {
    name: "audit.ledger",
    declared: true,
    description: "Writes every publish into the audit ledger.",
    events: ["entry.published", "changeset.published"],
    sites: [],
    types: [],
    kinds: [],
    locales: [],
    onFailure: "block",
    startAt: "beginning",
    maxAttempts: null,
    timeoutSeconds: 30,
    runsWhenRestored: false,
    includeOwnEvents: false,
    cursor: "975.1",
    cursorUpdatedAt: ago(40),
    pending: 14,
    oldestPendingAt: ago(42),
    parked: 0,
    retrying: 1,
    replaying: 0,
    waitingOn: { handler: "audit.ledger", event: "0195f3a2-3333-7000-8000-000000000009", eventType: "changeset.published", state: "retrying", attempts: 6, error: "The ledger answered 409: entry 'ledger-41' exists.", firstFailedAt: ago(42), lastFailedAt: ago(2), nextAttemptAt: inHours(0.05), reason: null },
  },
  removed: {
    name: "chat.articles",
    declared: false,
    description: null,
    events: [],
    sites: [],
    types: [],
    kinds: [],
    locales: [],
    onFailure: null,
    startAt: null,
    maxAttempts: null,
    timeoutSeconds: null,
    runsWhenRestored: false,
    includeOwnEvents: false,
    cursor: "602.4",
    cursorUpdatedAt: ago(60 * 24 * 9),
    pending: 0,
    oldestPendingAt: null,
    parked: 1,
    retrying: 0,
    replaying: 0,
    waitingOn: null,
  },
} satisfies { [name: string]: Json };

export const parkedFailures: Json = {
  items: [
    { handler: "search.mirror", event: "0195f3a2-3333-7000-8000-000000000001", eventType: "entry.published", state: "parked", attempts: 5, error: "Search service answered 400: field 'summary' too long.", firstFailedAt: ago(60 * 5), lastFailedAt: ago(60 * 4), nextAttemptAt: null, reason: null },
    { handler: "search.mirror", event: "0195f3a2-3333-7000-8000-000000000002", eventType: "entry.unpublished", state: "parked", attempts: 5, error: "Timed out after 30 seconds.", firstFailedAt: ago(60 * 3), lastFailedAt: ago(60 * 2), nextAttemptAt: null, reason: null },
    { handler: "chat.articles", event: "0195f3a2-3333-7000-8000-000000000003", eventType: "entry.published", state: "parked", attempts: 3, error: "HTTP 404 from chat.example.com", firstFailedAt: ago(60 * 24 * 10), lastFailedAt: ago(60 * 24 * 10), nextAttemptAt: null, reason: null },
  ],
};

/** What a handler's failure looks like when it only waited for another operation: no attempt counted, and the typed reason. */
const busyWait = {
  reason: "changesetBusy",
  attempts: 0,
  error: "ProblemException: Another operation held the changeset for longer than a write waits. Nothing was changed.",
};

/** The System section's host: webhooks, jobs, handlers and the event log as an administrator sees them. */
export function systemHost(options: SystemOptions = {}): Handler {
  const library = libraryHost();
  const permissions = options.permissions ?? ["webhooks.manage", "jobs.run", "handlers.manage", "audit.read"];
  const steppedUp = !options.needsStepUp;
  const tests: { [key: string]: Json }[] = [];
  const ledger = options.waiting ? { ...handlers.ledger, waitingOn: { ...handlers.ledger.waitingOn, ...busyWait } } : handlers.ledger;
  // A replay that waited is parked again, with the attempts it had.
  const parkedList = options.waiting
    ? { items: (parkedFailures as { items: Record<string, Json>[] }).items.map((f, i) => (i === 0 ? { ...f, ...busyWait, attempts: 5 } : f)) }
    : parkedFailures;
  return (call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    const dry = url.searchParams.get("dryRun") === "true";
    const body = (call.body ?? {}) as { [key: string]: Json };
    if (path === `${BASE}/access`) return ok(accessOf({ operations: systemOperations, permissions: ["content.read", "content.write", ...permissions] }));
    if (path === `${BASE}/events/types`) return ok(eventTypes);
    if (path === `${BASE}/events` && call.method === "GET") return ok(options.empty ? { items: [], next: null } : eventsAnswer(url.searchParams));
    // Webhooks
    if (path === `${BASE}/webhooks` && call.method === "GET") return ok({ items: options.empty ? [] : Object.values(webhooks) });
    if (path === `${BASE}/webhooks` && call.method === "POST") {
      if (body["where"] !== undefined && typeof body["where"] === "object" && body["where"] !== null && "nosuchfield" in body["where"])
        return problemOf(400, "bad_input", "badInput", "No type the webhook gets has the field 'nosuchfield'.", "Check the field names.", { errors: [{ pointer: "/where", code: "unknownField", message: "nosuchfield" }] });
      const made = { ...webhookBase, id: "0195f3a2-0000-7000-8000-000000000009", name: typeof body["name"] === "string" ? body["name"] : "new", kind: "events", source: "api", url: typeof body["url"] === "string" ? body["url"] : "", events: Array.isArray(body["events"]) ? body["events"] : [] };
      return dry ? ok({ webhook: made, secret: null }) : { status: 201, body: { webhook: made, secret: "whsec_9f8e7d6c5b4a39281706f5e4d3c2b1a0" } };
    }
    const hook = Object.values(webhooks).find((w) => path.startsWith(`${BASE}/webhooks/${w.id}`));
    if (hook) {
      if (path.endsWith("/deliveries")) return ok({ items: [...tests.filter((d) => d["webhook"] === hook.id), ...(deliveryList(hook.id) as { items: Json[] }).items] });
      if (path.endsWith("/test")) {
        const delivery = {
          ...((deliveryList(hook.id) as { items: Json[] }).items[0] as { [key: string]: Json }),
          id: `0195f3a2-1111-7000-8000-0000000001${String(tests.length).padStart(2, "0")}`,
          messageId: `msg_test${String(tests.length).padStart(2, "0")}`,
          type: "webhook.test",
          ...(options.testFails ? { state: "dead", lastStatus: 500, lastResponse: "Internal Server Error", lastError: "HTTP 500", deliveredAt: null } : {}),
        };
        // Recorded with the receiver's answer, as the core does.
        if (!dry) tests.unshift(delivery);
        return ok(delivery);
      }
      if (call.method === "PATCH") return updatedWebhook(hook, { ...body, enabled: body["enabled"] === true ? true : hook.enabled });
      if (path.endsWith("/delete")) return ok({ webhook: hook.id, deliveries: 3 });
      return ok(hook);
    }
    if (path.startsWith(`${BASE}/webhooks/deliveries/`) && path.endsWith("/redeliver")) return ok({ ...((deliveryList(webhooks.search.id) as { items: Json[] }).items[2] as { [key: string]: Json }), state: "pending" });
    // Jobs
    const list = [jobRow(jobs.prune, runOf("versions.prune", 1, "succeeded", 60 * 21, { trigger: "schedule", actor: null, result: { versions: 142, checkpoints: 37 } })), jobRow(jobs.retention, runOf("retention.expired", 2, "succeeded", 9, { trigger: "schedule", actor: null })), jobRow(jobs.report, null)];
    if (path === `${BASE}/jobs`) return ok({ items: list, schedulerOn: true, restored: options.restored === true });
    const run = /^\/api\/authoring\/v1\/jobs\/([^/]+)\/run$/.exec(path);
    if (run) {
      const name = decodeURIComponent(run[1] ?? "");
      const job = Object.values(jobs).find((j) => j.name === name);
      if (!job) return problemOf(404, "not_found", "job", `There is no job '${name}'.`, "List the jobs.");
      if (job.destructive && !steppedUp)
        return problemOf(403, "refused", "stepUpRequired", `Running '${name}' removes data, so from a session it needs a step-up.`, "Confirm it's you, then run it again.", { stepUp: "/auth/step-up?return=%2Fadmin%2Fsystem%2Fjobs" });
      if (job.inputRequired) {
        const input = body["input"];
        if (typeof input !== "object" || input === null || Array.isArray(input) || typeof (input as { [key: string]: Json })["title"] !== "string")
          return problemOf(400, "bad_input", "badInput", `The input for the job '${name}' is invalid: /title is required`, "See the job's input schema.", { errors: [{ pointer: "/title", code: "required", message: "is required" }] });
      }
      return { status: dry ? 200 : 202, body: runOf(name, 7, "queued", 0, { input: body["input"] ?? null }) };
    }
    const one = /^\/api\/authoring\/v1\/jobs\/([^/]+)$/.exec(path);
    if (one && one[1] !== "runs") {
      const job = Object.values(jobs).find((j) => j.name === decodeURIComponent(one[1] ?? ""));
      if (!job) return problemOf(404, "not_found", "job", "There is no such job.", "List the jobs.");
      return ok({
        job: jobRow(job, null),
        runs:
          job.name === "demo.report"
            ? [runOf(job.name, 3, "running", 0.2, { input: { title: "Weekly" } }), runOf(job.name, 4, "succeeded", 60, { input: { title: "Daily", count: 3 }, result: { title: "Daily", count: 3 } }), runOf(job.name, 5, "failed", 120, { input: { title: "x" }, error: "The report service timed out." })]
            : [runOf(job.name, 1, "succeeded", 60 * 21, { trigger: "schedule", actor: null, result: { versions: 142, checkpoints: 37 } })],
      });
    }
    // Event handlers
    if (path === `${BASE}/handlers`) return ok({ items: options.empty ? [] : Object.values({ ...handlers, ledger }), runnerOn: true, restored: options.restored === true });
    if (path === `${BASE}/handlers/failures`) return ok(options.empty ? { items: [] } : parkedList);
    const act = /^\/api\/authoring\/v1\/handlers\/([^/]+)\/(replay|skip|forget)$/.exec(path);
    if (act) {
      const name = decodeURIComponent(act[1] ?? "");
      if (act[2] === "replay") return ok({ handler: name, replaying: body["event"] ? 1 : 2 });
      if (act[2] === "skip") {
        const skipped = { ...ledger.waitingOn, state: "parked", nextAttemptAt: null };
        return dry ? { status: 200, headers: { "aronia-confirm-token": "ct_skip" }, body: { handler: name, skipped, cursor: "975.1" } } : ok({ handler: name, skipped, cursor: "975.2" });
      }
      return ok({ handler: name, cursor: true, failures: 1 });
    }
    return library(call);
  };
}

/** The members' section and a page under it, for who may read an entry (M20-D). */
export const visibilityIds = {
  section: "0195f3b0-0000-7000-8000-0000000007a1",
  page: "0195f3b0-0000-7000-8000-0000000007a2",
} as const;

export interface VisibilityOptions {
  /** The changeset the panel reads in; with it the page's visibility is changed there. */
  changeset?: string | null;
  /** access.mine without content.visibility (the panel is read-only). */
  readOnly?: boolean;
}

/** An entry as entries.get answers it, with its own visibility. */
function visibilityEntry(id: string, title: string, url: string, parent: string | null, visibility: string[], changed = false): Json {
  return {
    id,
    type: "landingPage",
    locale: "en",
    sys: {
      site: "main",
      visibility,
      effectiveVisibility: visibility[0] === "public" ? [] : [visibility],
      visibilityChanged: changed,
      version: "v1",
      revision: 2,
      status: "published",
      title,
      url,
      locales: ["en"],
      createdAt: ago(60 * 24 * 30),
      updatedAt: ago(60),
      publishedAt: ago(60 * 24),
      firstPublishedAt: ago(60 * 24 * 30),
      parent,
      leases: [],
    },
    fields: { title, slug: url.split("/").pop() ?? "" },
  };
}

/**
 * The library's host with the members' section (members only) and a page under it: entries.get for both, and
 * entries.setVisibility, whose dry run widens (with its confirm token) when the choice is everyone and narrows otherwise.
 */
export function visibilityHost(options: VisibilityOptions = {}): Handler {
  const library = libraryHost();
  return (call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    const changeset = url.searchParams.get("changeset");
    if (path === `${BASE}/access`) return ok(accessOf(options.readOnly ? { permissions: ["content.read", "content.write"] } : {}));
    if (path === `${BASE}/entries/${visibilityIds.section}`) return ok(visibilityEntry(visibilityIds.section, "For members", "/members", ids.home, ["members"]));
    if (path === `${BASE}/entries/${visibilityIds.page}`) {
      const inChangeset = options.changeset != null && changeset === options.changeset;
      return ok(visibilityEntry(visibilityIds.page, "Reading circle", "/members/reading-circle", visibilityIds.section, inChangeset ? ["members", "staff"] : ["public"], inChangeset));
    }
    if (path === `${BASE}/entries/${ids.home}`) return ok(visibilityEntry(ids.home, "Home", "/", null, ["public"]));
    if (path.endsWith("/visibility") && call.method === "POST") {
      const id = path.split("/").at(-2) ?? visibilityIds.page;
      const body = (call.body ?? {}) as { visibility?: string[] };
      const after = body.visibility ?? ["public"];
      const widens = after.includes("public");
      const dry = url.searchParams.get("dryRun") === "true";
      const visibility: Json = {
        before: ["members"],
        after,
        widens,
        pages: [
          { entry: id, before: [["members"]], after: widens ? [] : [after], widens },
          { entry: visibilityIds.page, before: [["members"]], after: widens ? [] : [after], widens },
        ],
        count: 14,
      };
      const result: Json = { entry: visibilityEntry(id, "For members", "/members", ids.home, after), visibility, dryRun: dry, warnings: [] };
      return dry ? { status: 200, headers: { "aronia-confirm-token": "ct_visibility" }, body: result } : ok(result);
    }
    return library(call);
  };
}
