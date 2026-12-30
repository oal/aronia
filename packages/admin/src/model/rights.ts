// What the actor may change about one entry (docs/spec/13-admin.md#permissions-in-the-admin, M21-B): the core's answer
// for the entry where the layer read has it (entries.get's sys.rights, sites.tree's items' rights, given only to an actor
// with a limited grant), else access.mine's row for the entry's site and type. The admin holds no rule here: it reads
// what the core decided, to leave out or disable what would be refused. The core still checks every call.
import type { Access } from "../app.js";
import type { TypeDef } from "./form.js";

/** The content permissions for an entry's variant read and for its invariant part (shared fields, place, deleting, moving). */
export interface Rights {
  variant: readonly string[];
  invariant: readonly string[];
}

/** Everything: while access.mine is unknown (the core decides). */
const EVERYTHING = ["content.write", "content.publish", "content.delete", "changesets.approve"] as const;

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
  if (access === undefined) return { variant: EVERYTHING, invariant: EVERYTHING };
  const row = typeRow(access, site, type);
  // Without a row for the type (a type access.mine doesn't list there), or for an actor whose grants there have no limits
  // (the core then gives no rights of its own), the operations decide alone, as without grant limits.
  if (!row || (row.limited ?? []).length === 0) return { variant: EVERYTHING, invariant: EVERYTHING };
  return { variant: row.permissions, invariant: row.permissions };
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

/** Whether the rights say the variant may be written (the form, discarding, saving a version). */
export function writes(rights: Rights): boolean {
  return rights.variant.includes("content.write");
}

/** Whether the invariant part may be written: fields shared by every locale, and the entry's place (moving it). */
export function writesShared(rights: Rights): boolean {
  return rights.invariant.includes("content.write");
}

/**
 * Whether the actor may change an entry's items in a matched list: adding, moving or removing an item changes every
 * language the entry has, which needs the right to write the part shared by every language as well as this variant.
 * A grant limited to some languages writes this language's texts only, and sys.rights leaves the invariant right out.
 */
export function writesEveryLanguage(rights: Rights): boolean {
  return writes(rights) && writesShared(rights);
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

/** Whether the actor may see entries of a type in a site (null: the shared ones), somewhere in it. For leaving out a link; the core decides. */
export function mayRead(access: Access | undefined, site: string | null, type: string): boolean {
  return mayChangeSomewhere(access, site, type, "content.read");
}
