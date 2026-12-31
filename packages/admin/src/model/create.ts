// Where a new entry goes when the admin offers to create one: the one rule for the type list, the command palette and a
// reference field's Create new (docs/spec/13-admin.md#content). It chooses only what to offer; the core checks every
// rule again.
import { typeForFile } from "./assets.js";
import { allowedIn, needsSite, type FormModel, type TypeDef } from "./form.js";

/** A site as creating needs to know it: its id, its locales and its default locale (from sites.list). */
export interface CreationSite {
  readonly id: string;
  readonly locales: readonly string[];
  readonly defaultLocale: string;
}

/**
 * Where a new entry is created from.
 *
 * `locale` is the open form's locale for a reference, and for a type list, the page tree, statistics or the palette
 * the locale that came with that place (a type list's filter, a finding's locale, or the site's default). It is kept
 * for an entry in a site only when the entry is created in `site` and that site has it.
 *
 * `site` is the open entry's site for a reference (null for a shared entry), and the site the switcher is on for a
 * type list or the palette (null under All sites).
 */
export type CreationPlace =
  | { readonly from: "typeList"; readonly site: string | null; readonly locale: string | null }
  | { readonly from: "palette"; readonly site: string | null; readonly locale: string | null }
  | { readonly from: "reference"; readonly site: string | null; readonly locale: string | null; readonly required: boolean };

export interface CreationInput {
  readonly type: TypeDef;
  readonly place: CreationPlace;
  /** The sites the host serves the person (useSite().sites), in its order. */
  readonly sites: readonly CreationSite[];
  /** Whether the site list has loaded; while it loads, a reference in an entry keeps the entry's site. */
  readonly sitesLoaded?: boolean | undefined;
  /** The site picked in the create dialog, if any. */
  readonly pickedSite?: string | null | undefined;
  /** Whether the person may make the type in a site (null: one that belongs to no site), from rights.ts. Left out: anywhere. */
  readonly may?: ((type: TypeDef, site: string | null) => boolean) | undefined;
}

export interface CreationTarget {
  /** Whether the type may be offered at all. */
  readonly offered: boolean;
  /** The sites it may be created in: none for a type that may be shared. */
  readonly possibleSites: readonly string[];
  /** The site entries.create sends, or null (a type that may be shared, or a type not offered). */
  readonly site: string | null;
  /** Whether the create step asks the person to choose among possibleSites. */
  readonly ask: boolean;
  /** The locale entries.create sends, or null for a type that isn't localized. */
  readonly locale: string | null;
}

const NOT_OFFERED: CreationTarget = { offered: false, possibleSites: [], site: null, ask: false, locale: null };

/**
 * What creating an entry of `type` from `place` offers and sends:
 *
 * - A type that may be shared never gets a site. A localized one gets the place's (or the open form's) locale, else
 *   the default locale of the place's site.
 * - A type that needs a site has as possible sites those it allows that the person can see. A reference in an entry
 *   of a site has only that entry's site (and is not offered if the type isn't allowed there, or once the site list has
 *   loaded without it; while it loads the entry's site is kept). From the palette with a site in the switcher, only
 *   types allowed in that site are offered (a type list opened for a type with one possible site still uses it). One
 *   possible site is used; else the switcher's site when it is possible; else the create step asks, using the picked
 *   site when it is still possible. No possible site: not offered.
 * - A site where the person may not make the type (`may`) counts as one it isn't allowed in.
 * - A required reference in a shared entry offers only types that may be shared.
 * - A localized entry in a site keeps the place's locale when it is created in the place's site and that site has it;
 *   otherwise it uses the created site's default. A reference uses the open form's locale under the same condition.
 */
export function creationTarget(input: CreationInput): CreationTarget {
  const { type, place, sites, sitesLoaded = true, pickedSite = null, may = () => true } = input;
  const allowed = (site: string) => allowedIn(type, site) && may(type, site);
  const isReference = place.from === "reference";

  if (isReference && place.site === null && place.required && needsSite(type)) return NOT_OFFERED;

  if (!needsSite(type)) {
    if (!may(type, null)) return NOT_OFFERED;
    const locale = type.localized ? (place.locale ?? sites.find((s) => s.id === place.site)?.defaultLocale ?? null) : null;
    return { offered: true, possibleSites: [], site: null, ask: false, locale };
  }

  // With a site in the switcher the palette offers only types allowed there.
  if (place.from === "palette" && place.site !== null && !allowed(place.site)) return NOT_OFFERED;

  let possibleSites: string[];
  if (isReference && place.site !== null) {
    if (!allowed(place.site)) return NOT_OFFERED;
    if (sitesLoaded && !sites.some((s) => s.id === place.site)) return NOT_OFFERED;
    possibleSites = [place.site];
  } else {
    possibleSites = sites.filter((s) => allowed(s.id)).map((s) => s.id);
    if (possibleSites.length === 0) return NOT_OFFERED;
  }

  let site: string;
  let ask: boolean;
  if (possibleSites.length === 1) {
    site = possibleSites[0]!;
    ask = false;
  } else if (!isReference && place.site !== null && possibleSites.includes(place.site)) {
    site = place.site;
    ask = false;
  } else {
    ask = true;
    site = pickedSite !== null && possibleSites.includes(pickedSite) ? pickedSite : possibleSites[0]!;
  }

  let locale: string | null = null;
  if (type.localized) {
    const target = sites.find((s) => s.id === site);
    if (isReference) {
      // While the site list loads (target undefined), the open form's locale is kept.
      const kept = place.locale !== null && (target === undefined || target.locales.includes(place.locale)) ? place.locale : null;
      locale = kept ?? target?.defaultLocale ?? place.locale ?? null;
    } else {
      const kept =
        place.site !== null && site === place.site && place.locale !== null && (target === undefined || target.locales.includes(place.locale))
          ? place.locale
          : null;
      locale = kept ?? target?.defaultLocale ?? null;
    }
  }

  return { offered: true, possibleSites, site, ask, locale };
}

/** Where an uploaded file's asset entry goes. */
export interface UploadTarget {
  readonly type: string;
  /** What entries.create sends; null for none. */
  readonly site: string | null;
  readonly locale: string | null;
  /** Whether the person is asked to choose among possibleSites before the entry is made. */
  readonly ask: boolean;
  readonly possibleSites: readonly string[];
}

/**
 * The asset type an upload goes into and its site and locale: the type among `candidates` that fits the file, one that
 * can be created in this place first, with creationTarget's answer for it. A type that may be shared isn't given a site,
 * except from a reference field on an entry of a site, whose uploads are that site's. When creationTarget doesn't offer
 * the type, the place's site is sent and the core says why it refuses. Null when the model has no type to take it.
 */
export function uploadTarget(input: {
  readonly model: FormModel;
  readonly candidates: readonly string[];
  readonly mediaType: string;
  readonly place: CreationPlace;
  readonly sites: readonly CreationSite[];
  readonly sitesLoaded?: boolean | undefined;
  readonly pickedSite?: string | null | undefined;
}): UploadTarget | null {
  const { model, place, sites, sitesLoaded, pickedSite } = input;
  const targetOf = (type: TypeDef) => creationTarget({ type, place, sites, sitesLoaded, pickedSite });
  const rank = (key: string) => {
    const type = model.types.get(key);
    if (!type || !targetOf(type).offered) return 2;
    return allowedIn(type, place.site) ? 0 : 1;
  };
  const key = typeForFile(model, [...input.candidates].sort((a, b) => rank(a) - rank(b)), input.mediaType);
  const type = key === undefined ? undefined : model.types.get(key);
  if (!type) return null;
  const target = targetOf(type);
  if (!target.offered) return { type: type.key, site: place.site, locale: type.localized ? place.locale : null, ask: false, possibleSites: [] };
  const own = place.from === "reference" ? place.site : null;
  return { type: type.key, site: needsSite(type) ? target.site : own, locale: target.locale, ask: target.ask, possibleSites: target.possibleSites };
}

/** A reference field's place: the open entry's site (null when shared) and whether the reference is required. */
export interface ReferenceScope {
  site: string | null;
  required: boolean;
}
