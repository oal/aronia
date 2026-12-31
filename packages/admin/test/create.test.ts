import { describe, expect, it } from "vitest";
import { creationTarget, uploadTarget, type CreationPlace, type CreationSite, type CreationTarget } from "../src/model/create.js";
import type { FormModel, TypeDef } from "../src/model/form.js";

const sites: readonly CreationSite[] = [
  { id: "main", locales: ["en", "nb"], defaultLocale: "en" },
  { id: "docs", locales: ["en", "nb"], defaultLocale: "nb" },
  { id: "other", locales: ["en"], defaultLocale: "en" },
];

function typeOf(overrides: Partial<TypeDef> = {}): TypeDef {
  return {
    key: "quote",
    kind: "entry",
    label: "Quote",
    description: null,
    localized: false,
    titleField: "text",
    singleton: false,
    singletonKey: null,
    assetKind: null,
    hasRoute: false,
    tree: false,
    parentTypes: null,
    childTypes: null,
    leaf: false,
    visibility: null,
    sites: null,
    redirects: false,
    writeMode: false,
    fields: [],
    ...overrides,
  };
}

const shared = (localized = false) => typeOf({ localized });
const page = (localized = false) => typeOf({ kind: "page", hasRoute: true, tree: true, localized });
const singleton = (localized = false) => typeOf({ singleton: true, localized });
const redirect = (localized = false) => typeOf({ redirects: true, localized });
const limited = (allowed: string[], localized = false) => typeOf({ sites: allowed, localized });

const list = (site: string | null, locale: string | null = null): CreationPlace => ({ from: "typeList", site, locale });
const palette = (site: string | null, locale: string | null = null): CreationPlace => ({ from: "palette", site, locale });
const reference = (site: string | null, locale: string | null = null, required = false): CreationPlace => ({ from: "reference", site, locale, required });

const notOffered: CreationTarget = { offered: false, possibleSites: [], site: null, ask: false, locale: null };

interface Case {
  name: string;
  type: TypeDef;
  place: CreationPlace;
  sites?: readonly CreationSite[];
  sitesLoaded?: boolean;
  pickedSite?: string | null;
  expected: CreationTarget;
}

const cases: Case[] = [
  // A type that may be shared: no site, and the locale main sent.
  {
    name: "shared type from a type list",
    type: shared(),
    place: list("main"),
    expected: { offered: true, possibleSites: [], site: null, ask: false, locale: null },
  },
  {
    name: "localized shared type from a type list falls back to its site's default as main did",
    type: shared(true),
    place: list("main"),
    expected: { offered: true, possibleSites: [], site: null, ask: false, locale: "en" },
  },
  {
    name: "localized shared type from the palette keeps the palette's locale under All sites",
    type: shared(true),
    place: palette(null, "nb"),
    expected: { offered: true, possibleSites: [], site: null, ask: false, locale: "nb" },
  },
  {
    name: "localized shared type from an entry keeps the open form's locale",
    type: shared(true),
    place: reference("main", "nb"),
    expected: { offered: true, possibleSites: [], site: null, ask: false, locale: "nb" },
  },
  {
    name: "required reference on a shared entry still offers a shared type",
    type: shared(),
    place: reference(null, null, true),
    expected: { offered: true, possibleSites: [], site: null, ask: false, locale: null },
  },

  // Type list or palette: allowed and visible sites; one, else the switcher's, else ask.
  {
    name: "page from a type list in one visible site",
    type: page(),
    place: list("docs"),
    expected: { offered: true, possibleSites: ["main", "docs", "other"], site: "docs", ask: false, locale: null },
  },
  {
    name: "page from the palette under All sites asks and defaults to the first site",
    type: page(),
    place: palette(null),
    expected: { offered: true, possibleSites: ["main", "docs", "other"], site: "main", ask: true, locale: null },
  },
  {
    name: "localized page from the palette under All sites uses the picked site's default locale, not the place's",
    type: page(true),
    place: palette(null, "en"),
    pickedSite: "docs",
    expected: { offered: true, possibleSites: ["main", "docs", "other"], site: "docs", ask: true, locale: "nb" },
  },
  {
    name: "localized page from a type list keeps the list's locale when created in that site and it has it",
    type: page(true),
    place: list("main", "nb"),
    expected: { offered: true, possibleSites: ["main", "docs", "other"], site: "main", ask: false, locale: "nb" },
  },
  {
    name: "localized page from a type list falls back to that site's default when it lacks the list's locale",
    type: page(true),
    place: list("main", "de"),
    expected: { offered: true, possibleSites: ["main", "docs", "other"], site: "main", ask: false, locale: "en" },
  },
  {
    name: "localized page from a type list doesn't keep the list's locale when created in another site",
    type: limited(["docs"], true),
    place: list("main", "en"),
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "nb" },
  },
  {
    name: "localized page from the palette in a chosen site keeps the place's locale when the site has it",
    type: page(true),
    place: palette("docs", "en"),
    expected: { offered: true, possibleSites: ["main", "docs", "other"], site: "docs", ask: false, locale: "en" },
  },
  {
    name: "page from a type list whose switcher site is not visible asks instead",
    type: page(),
    place: list("hidden"),
    expected: { offered: true, possibleSites: ["main", "docs", "other"], site: "main", ask: true, locale: null },
  },
  {
    name: "type list opened for a type with one possible site still uses that site",
    type: limited(["docs"], true),
    place: list("main", "en"),
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "nb" },
  },
  {
    name: "palette with a site in the switcher doesn't offer a type allowed only in another site",
    type: limited(["docs"], true),
    place: palette("main", "en"),
    expected: notOffered,
  },
  {
    name: "palette with a site in the switcher offers a type allowed there and uses that site",
    type: limited(["docs"], true),
    place: palette("docs", "nb"),
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "nb" },
  },
  {
    name: "type allowed in one visible site uses it under All sites without asking",
    type: limited(["docs"], true),
    place: palette(null, "en"),
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "nb" },
  },
  {
    name: "type allowed in several visible sites uses the switcher's when allowed",
    type: limited(["main", "docs"]),
    place: list("docs"),
    expected: { offered: true, possibleSites: ["main", "docs"], site: "docs", ask: false, locale: null },
  },
  {
    name: "type allowed in several visible sites asks under All sites and uses a valid pick",
    type: limited(["main", "docs"]),
    place: palette(null, "en"),
    pickedSite: "docs",
    expected: { offered: true, possibleSites: ["main", "docs"], site: "docs", ask: true, locale: null },
  },
  {
    name: "a picked site that left the list is cleared and the first possible site is asked with",
    type: limited(["main", "docs"]),
    place: palette(null),
    pickedSite: "other",
    expected: { offered: true, possibleSites: ["main", "docs"], site: "main", ask: true, locale: null },
  },
  {
    name: "type allowed only in an unseen site is not offered",
    type: limited(["hidden"]),
    place: palette(null),
    expected: notOffered,
  },
  {
    name: "type whose only allowed site is not visible from a type list is not offered",
    type: limited(["hidden"]),
    place: list("main"),
    expected: notOffered,
  },
  {
    name: "singleton needs a site and asks under All sites",
    type: singleton(),
    place: list(null),
    expected: { offered: true, possibleSites: ["main", "docs", "other"], site: "main", ask: true, locale: null },
  },
  {
    name: "redirect needs a site and uses the switcher's site",
    type: redirect(),
    place: palette("docs"),
    expected: { offered: true, possibleSites: ["main", "docs", "other"], site: "docs", ask: false, locale: null },
  },

  // Reference field on an entry in a site: only that entry's site, for every type that needs one.
  {
    name: "reference on an entry in a site offers a page only in that entry's site",
    type: page(true),
    place: reference("docs", "en"),
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "en" },
  },
  {
    name: "reference on an entry keeps the form's locale when the entry's site has it",
    type: limited(["main", "docs"], true),
    place: reference("docs", "en"),
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "en" },
  },
  {
    name: "reference on an entry uses the entry's site default when the form's locale isn't its own",
    type: limited(["main", "docs"], true),
    place: reference("docs", "de"),
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "nb" },
  },
  {
    name: "reference on an entry keeps its site while the site list loads",
    type: page(),
    place: reference("main", "nb"),
    sites: [],
    sitesLoaded: false,
    expected: { offered: true, possibleSites: ["main"], site: "main", ask: false, locale: null },
  },
  {
    name: "reference on an entry is not offered when the loaded site list no longer has its site",
    type: page(),
    place: reference("main", "nb"),
    sites: [sites[1]!],
    expected: notOffered,
  },
  {
    name: "reference on an entry never falls back to another visible site",
    type: limited(["main", "docs"]),
    place: reference("main"),
    sites: [sites[1]!, sites[2]!],
    expected: notOffered,
  },
  {
    name: "reference on an entry is not offered when the type isn't allowed there",
    type: limited(["docs"]),
    place: reference("main"),
    expected: notOffered,
  },
  {
    name: "required reference on a shared entry is not offered a type that needs a site",
    type: limited(["main", "docs"]),
    place: reference(null, null, true),
    expected: notOffered,
  },
  {
    name: "optional reference on a shared entry offers a type allowed in one visible site without asking",
    type: limited(["docs"], true),
    place: reference(null, "en"),
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "en" },
  },
  {
    name: "optional reference on a shared entry falls back to the created site's default when the form's locale isn't its own",
    type: limited(["docs"], true),
    place: reference(null, "de"),
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "nb" },
  },
  {
    name: "optional reference on a shared entry asks between visible sites and uses the picked one's default locale",
    type: limited(["main", "docs"], true),
    place: reference(null, "de"),
    pickedSite: "docs",
    expected: { offered: true, possibleSites: ["main", "docs"], site: "docs", ask: true, locale: "nb" },
  },
  {
    name: "optional reference on a shared entry doesn't fall back to an unseen site",
    type: limited(["main", "hidden"], true),
    place: reference(null, "en"),
    expected: { offered: true, possibleSites: ["main"], site: "main", ask: false, locale: "en" },
  },
  {
    name: "localized type from a reference on an entry while the site list loads keeps the form's locale",
    type: limited(["main", "docs"], true),
    place: reference("docs", "en"),
    sites: [],
    sitesLoaded: false,
    expected: { offered: true, possibleSites: ["docs"], site: "docs", ask: false, locale: "en" },
  },
];

describe("creationTarget", () => {
  for (const c of cases) {
    it(c.name, () => {
      const result = creationTarget({
        type: c.type,
        place: c.place,
        sites: c.sites ?? sites,
        ...(c.sitesLoaded !== undefined ? { sitesLoaded: c.sitesLoaded } : {}),
        ...(c.pickedSite !== undefined ? { pickedSite: c.pickedSite } : {}),
      });
      expect(result).toEqual(c.expected);
    });
  }
});

describe("uploadTarget", () => {
  const image = (key: string, extra: Partial<TypeDef> = {}) => typeOf({ key, kind: "asset", assetKind: "image", ...extra });
  const modelOf = (...types: TypeDef[]): FormModel => ({ types: new Map(types.map((t) => [t.key, t])), objects: new Map(), enums: new Map(), labels: {} });
  const of = (model: FormModel, place: CreationPlace) => uploadTarget({ model, candidates: [...model.types.keys()], mediaType: "image/png", place, sites });

  it("leaves a shared type without a site from the library, and gives it the entry's site from a reference", () => {
    const model = modelOf(image("image"));
    expect(of(model, list("docs"))).toMatchObject({ type: "image", site: null });
    expect(of(model, reference("docs"))).toMatchObject({ type: "image", site: "docs" });
    expect(of(model, reference(null))).toMatchObject({ type: "image", site: null });
  });

  it("takes a type allowed in the place's site before another of the same kind", () => {
    const model = modelOf(image("docsImage", { sites: ["docs"] }), image("image"));
    expect(of(model, list("main"))).toMatchObject({ type: "image", site: null });
    expect(of(model, list("docs"))).toMatchObject({ type: "docsImage", site: "docs" });
    expect(of(model, reference("main"))).toMatchObject({ type: "image", site: "main" });
  });

  it("sends the place's site for a type that isn't offered there, for the core to refuse", () => {
    const model = modelOf(image("docsImage", { sites: ["docs"] }));
    expect(of(model, reference("main"))).toMatchObject({ type: "docsImage", site: "main", ask: false });
    expect(of(model, reference(null, null, true))).toMatchObject({ type: "docsImage", site: null, ask: false });
  });

  it("is null when the model has no asset type to take the file", () => {
    expect(of(modelOf(), list(null))).toBeNull();
  });
});

describe("creationTarget for a person whose grant is limited", () => {
  const onlyIn = (...allowed: (string | null)[]) => (_: TypeDef, site: string | null) => allowed.includes(site);

  it("offers a type that may be shared only to someone who may make one of no site", () => {
    expect(creationTarget({ type: shared(), place: list("main"), sites, may: onlyIn("main") })).toEqual(notOffered);
    expect(creationTarget({ type: shared(), place: list("main"), sites, may: onlyIn(null) }).offered).toBe(true);
  });

  it("counts a site they can't make it in as one it isn't allowed in", () => {
    expect(creationTarget({ type: page(), place: list(null), sites, may: onlyIn("docs") })).toMatchObject({ offered: true, possibleSites: ["docs"], site: "docs", ask: false });
    expect(creationTarget({ type: page(), place: list(null), sites, may: onlyIn() })).toEqual(notOffered);
    expect(creationTarget({ type: page(), place: palette("main"), sites, may: onlyIn("docs") })).toEqual(notOffered);
    expect(creationTarget({ type: page(), place: reference("main"), sites, may: onlyIn("docs") })).toEqual(notOffered);
  });
});
