// What the actor may change about one entry (docs/spec/13-admin.md#permissions-in-the-admin, M21-B): the core's answer
// for the entry where the layer read has it (entries.get's sys.rights, sites.tree's items' rights, given only to an actor
// with a limited grant), else access.mine's row for the entry's site and type. The admin holds no rule here: it reads
// what the core decided, to leave out or disable what would be refused. The core still checks every call.
import type { Access } from "../app.js";
import { needsSite, type TypeDef } from "./form.js";

/** The content permissions for an entry's variant read and for its invariant part (shared fields, place, deleting, moving). */
export interface Rights {
  variant: readonly string[];
  invariant: readonly string[];
  /** The core says whether the actor may change the items of a matched list here (its `sys.rights`). */
  matchedItems?: boolean;
  /** Whether a copy of the entry may be made, beside it. */
  duplicate?: boolean;
}

/** Everything: while access.mine is unknown (the core decides). */
const EVERYTHING = ["content.write", "content.publish", "content.delete", "changesets.approve"] as const;
const EVERYTHING_RIGHTS: Rights = { variant: EVERYTHING, invariant: EVERYTHING, matchedItems: true };

/** access.mine's row for a site's type (an entry of no site: `unsited`). */
function typeRow(access: Access, site: string | null, type: string) {
  const rows = site ? access.sites.filter((s) => s.site === site).flatMap((s) => s.types) : (access.unsited ?? []);
  return rows.find((ty) => ty.type === type);
}

/**
 * The actor's rights for an entry: the core's own answer for it when given, else what access.mine says the actor may do
 * with every entry of its type there (true while access.mine is unknown).
 */
export function rightsFor(access: Access | undefined, site: string | null, type: string, given: Rights | null | undefined): Rights {
  if (given) return given;
  if (access === undefined) return EVERYTHING_RIGHTS;
  const row = typeRow(access, site, type);
  // Without a row for the type (a type access.mine doesn't list there), or for an actor whose grants there have no limits
  // (the core then gives no rights of its own), the operations decide alone, as without grant limits.
  if (!row || (row.limited ?? []).length === 0) return EVERYTHING_RIGHTS;
  return { variant: row.permissions, invariant: row.permissions, matchedItems: (row.limited ?? []).length === 0 && row.permissions.includes("content.write") };
}

/**
 * Whether the actor's grants let it change something of entries of a type there somewhere: anywhere (the type's own
 * permissions) or under a subtree, in some locales or for its own entries (`limited`). For offering a create; the core
 * checks the place.
 */
export function mayChangeSomewhere(access: Access | undefined, site: string | null, type: string, permission = "content.write"): boolean {
  if (access === undefined) return true;
  const row = typeRow(access, site, type);
  if (!row) return true;
  return row.permissions.includes(permission) || (row.limited ?? []).some((l) => l.permissions.includes(permission));
}

/** Where a new entry of a type may be made: anywhere in its site, or only under some pages of it (right under one, or further down). */
export interface CreatePlace {
  anywhere: boolean;
  under: readonly string[];
}

/** Where the actor may make an entry of the type in a site, as the core says (access.mine's `create`, given to an actor with a limited grant). */
export function createPlace(access: Access | undefined, site: string | null, type: TypeDef): CreatePlace {
  const at = needsSite(type) ? site : null;
  const given = access === undefined ? undefined : typeRow(access, at, type.key)?.create;
  return given ?? { anywhere: mayChangeSomewhere(access, at, type.key), under: [] };
}

/** Whether New may be offered for the type there. Only a page of the tree is given a place, so any other type needs all of the site. */
export function mayCreate(access: Access | undefined, site: string | null, type: TypeDef): boolean {
  const place = createPlace(access, site, type);
  return place.anywhere || (type.tree && place.under.length > 0);
}

/** Whether an entry of the type may be made under a page: `path` is the page and those above it. */
export function mayCreateUnder(access: Access | undefined, site: string | null, type: TypeDef, path: readonly string[]): boolean {
  const place = createPlace(access, site, type);
  return place.anywhere || place.under.some((id) => path.includes(id));
}

/** Whether Duplicate may be offered: the core's answer for the entry when given, else whether its invariant part may be written. */
export function mayDuplicate(rights: Rights): boolean {
  return rights.duplicate ?? writesShared(rights);
}

/** Whether the rights say the variant may be written (the form, discarding, saving a version). */
export function writes(rights: Rights): boolean {
  return rights.variant.includes("content.write");
}

/** Whether the invariant part may be written: fields shared by every locale, and the entry's place (moving it). */
export function writesShared(rights: Rights): boolean {
  return rights.invariant.includes("content.write");
}

/** Whether the core's rights say the actor may change an entry's items in a matched list. */
export function writesMatchedItems(rights: Rights): boolean {
  return rights.matchedItems === true;
}

/** The top fields of an entry that the actor lacks the permission for. */
export function readOnlyFieldsOf(access: Access | undefined, type: TypeDef, site: string | null, given: Rights | null | undefined): Set<string> {
  return new Set([
    ...(access?.sites.find((s) => s.site === site)?.types.find((ty) => ty.type === type.key)?.readOnlyFields ?? []),
    // A grant limited to locales writes the variant, not the fields every locale shares.
    ...(type.localized && !writesShared(rightsFor(access, site, type.key, given)) ? type.fields.filter((f) => !f.localized).map((f) => f.key) : []),
  ]);
}

/**
 * Whether grant limits leave part of a site read-only for the actor: some type there is changed only under a subtree, in
 * some locales or for the actor's own entries. Says why pages show read-only.
 */
export function limitedIn(access: Access | undefined, site: string | null): boolean {
  if (access === undefined || site === null) return false;
  return access.sites.filter((s) => s.site === site).some((s) => s.types.some((r) => (r.limited ?? []).length > 0));
}

/**
 * Whether the actor reads what is in a site (null: what belongs to none). A grant's site narrows reading and its other limits don't
 * (docs/spec/09-security.md#grant-limits-m21), so every type is read in each site access.mine lists. For leaving out a link; the core decides.
 */
export function mayRead(access: Access | undefined, site: string | null): boolean {
  if (access === undefined) return true;
  return access.permissions.includes("content.read") && (site === null || access.sites.some((s) => s.site === site));
}

/**
 * Where a person with a limited grant has their own work in a site, for a first page: a section, else the first type (`types`) they may write
 * every entry of. Null: no such place, or no limits.
 */
export function ownPlace(access: Access | undefined, site: string, types: readonly TypeDef[]): { page: string } | { type: string } | null {
  if (access === undefined) return null;
  const page = types.flatMap((type) => createPlace(access, site, type).under)[0];
  if (page !== undefined) return { page };
  const type = types.find((ty) => typeRow(access, needsSite(ty) ? site : null, ty.key)?.permissions.includes("content.write"));
  return type === undefined ? null : { type: type.key };
}
