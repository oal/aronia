// Grant limits in People (docs/spec/13-admin.md#people, M21-B): a role given only in a site, under a page (a subtree),
// for some content types, in some locales, or for the person's own entries. Shown beside each person's roles, and
// added or removed in the roles and invitation dialogs. Nothing here decides what may be given: the core refuses a grant
// wider than the giver's own (`missingPermission`) and a limit the model doesn't have (`badInput`), and the dialog shows
// its refusal as it comes.
import { useQuery } from "@tanstack/react-query";
import { useId, useState } from "react";
import { useApp, useSite } from "../app.js";
import { Button, CheckboxField, SelectField, type Option } from "../components/ui.js";
import { useI18n, type I18n } from "../i18n/i18n.js";
import { typeLabel } from "../model/form.js";
import { useEntryTitles, useFormModel } from "./changeset/PublishProblems.js";

/** A grant with its limits, as users.setRoles and users.invite take it (and users.list's roles carry their limits). */
export interface Grant {
  role: string;
  site?: string | null | undefined;
  subtree?: string | null | undefined;
  types?: readonly string[] | null | undefined;
  locales?: readonly string[] | null | undefined;
  ownOnly?: boolean | null | undefined;
}

/** A role as users.list gives it: where it comes from, and its limits (null: everywhere). */
export interface HeldRole {
  role: string;
  source: string;
  sourceName?: string | null | undefined;
  limits?: Omit<Grant, "role"> | null | undefined;
}

/** Whether a grant has any limit (else it is the role everywhere). */
export function isLimited(limits: Omit<Grant, "role"> | null | undefined): boolean {
  return (
    limits !== null &&
    limits !== undefined &&
    (Boolean(limits.site) || Boolean(limits.subtree) || (limits.types ?? null) !== null || (limits.locales ?? null) !== null || limits.ownOnly === true)
  );
}

/** A grant as users.setRoles takes it: only the limits that are set. */
export function grantInput(grant: Grant): { role: string; site?: string; subtree?: string; types?: string[]; locales?: string[]; ownOnly?: boolean } {
  return {
    role: grant.role,
    ...(grant.site ? { site: grant.site } : {}),
    ...(grant.subtree ? { subtree: grant.subtree } : {}),
    ...(grant.types ? { types: [...grant.types] } : {}),
    ...(grant.locales ? { locales: [...grant.locales] } : {}),
    ...(grant.ownOnly ? { ownOnly: true } : {}),
  };
}

/** The same grant (role and limits), for removing one from a list. */
function sameGrant(a: Grant, b: Grant): boolean {
  return JSON.stringify(grantInput(a)) === JSON.stringify(grantInput(b));
}

/** A grant's limits in words: "in main, under Blog, articles and tags, in en and nb, own entries only". */
export function limitsText(limits: Omit<Grant, "role">, i18n: Pick<I18n, "t" | "list">, names: { page: (id: string) => string; type: (key: string) => string }): string {
  const parts = [
    ...(limits.site ? [i18n.t("grants.in", { site: limits.site })] : []),
    ...(limits.subtree ? [i18n.t("grants.under", { page: names.page(limits.subtree) })] : []),
    ...(limits.types ? [i18n.t("grants.types", { types: i18n.list(limits.types.map(names.type)) })] : []),
    ...(limits.locales ? [i18n.t("grants.locales", { locales: i18n.list([...limits.locales]) })] : []),
    ...(limits.ownOnly ? [i18n.t("grants.own")] : []),
  ];
  return parts.join(", ");
}

/** Names for a grant's subtree pages and types, read as needed (titles of the pages, the model's type labels). */
export function useLimitNames(
  grants: readonly (Omit<Grant, "role"> | null | undefined)[],
  known?: ReadonlyMap<string, string>,
): { page: (id: string) => string; type: (key: string) => string } {
  const { t } = useI18n();
  const model = useFormModel();
  const titles = useEntryTitles(grants.flatMap((g) => (g?.subtree ? [g.subtree] : [])), null);
  return {
    // A page the dialog's tree already listed is named from it at once; others once their read comes back.
    page: (id) => titles.get(id)?.title ?? known?.get(id) ?? t("entry.untitled"),
    type: (key) => (model.types.has(key) ? typeLabel(model, key) : key),
  };
}

/** A role with its limits, as People shows it beside a person: the role, then where it applies. */
export function GrantLimitsText({ limits, names }: { limits: Omit<Grant, "role">; names: { page: (id: string) => string; type: (key: string) => string } }) {
  const i18n = useI18n();
  return (
    <span className="role-limits" data-testid="role-limits">
      {limitsText(limits, i18n, names)}
    </span>
  );
}

/**
 * The limited grants a person is given here: each with Remove, and a form to add one (a role, then a site, a page whose
 * subtree it covers, content types, locales and own entries; every limit optional). Grants held otherwise
 * (configuration, a provider) are listed without Remove.
 */
export function LimitedGrants({
  roles,
  grants,
  held,
  onChange,
  isDisabled,
  roleLabel,
}: {
  roles: readonly { name: string }[];
  grants: readonly Grant[];
  held: readonly HeldRole[];
  onChange: (grants: Grant[]) => void;
  isDisabled?: boolean;
  roleLabel: (role: string) => string;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const { sites } = useSite();
  const disabled = isDisabled ?? false;
  const model = useFormModel();
  const headingId = useId();
  const [role, setRole] = useState<string>(roles[0]?.name ?? "");
  const [site, setSite] = useState<string>(sites[0]?.id ?? "");
  const [subtree, setSubtree] = useState<string>("");
  const [types, setTypes] = useState<string[]>([]);
  const [locales, setLocales] = useState<string[]>([]);
  const [own, setOwn] = useState(false);
  // The site's pages to choose a subtree from: the first levels of its tree (as the shared draft has them).
  const tree = useQuery({
    queryKey: ["grant-pages", site],
    enabled: site !== "",
    queryFn: () => api.call("sites.tree", { site, depth: 3, limit: 200 }),
    staleTime: 60_000,
  });
  const known = new Map((tree.data?.items ?? []).flatMap((p) => (p.title ? [[p.id, p.title] as const] : [])));
  const names = useLimitNames([...grants, ...held.map((h) => h.limits)], known);
  const siteOptions: Option<string>[] = [{ id: "", label: t("grants.everySite") }, ...sites.map((s) => ({ id: s.id, label: s.id }))];
  const pageOptions: Option<string>[] = [
    { id: "", label: t("grants.wholeSite") },
    ...(tree.data?.items ?? []).map((p) => ({ id: p.id, label: `${" ".repeat(p.depth)}${p.title ?? t("entry.untitled")}` })),
  ];
  const typeChoices = [...model.types.values()].filter((ty) => ty.kind !== "component");
  const siteLocales = sites.find((s) => s.id === site)?.locales ?? [...new Set(sites.flatMap((s) => s.locales))];
  const add = () => {
    if (role === "") return;
    const grant: Grant = {
      role,
      ...(site ? { site } : {}),
      ...(site && subtree ? { subtree } : {}),
      ...(types.length > 0 ? { types } : {}),
      ...(locales.length > 0 ? { locales } : {}),
      ...(own ? { ownOnly: true } : {}),
    };
    if (!isLimited(grant)) return;
    if (!grants.some((g) => sameGrant(g, grant))) onChange([...grants, grant]);
    setSubtree("");
    setTypes([]);
    setLocales([]);
    setOwn(false);
  };
  const toggle = (list: string[], value: string, on: boolean) => (on ? [...list, value] : list.filter((v) => v !== value));
  const limited = held.filter((h) => isLimited(h.limits));
  return (
    <section className="limited-grants" aria-labelledby={headingId} data-testid="limited-grants">
      <h3 id={headingId} className="field-label">
        {t("grants.title")}
      </h3>
      <p className="field-description">{t("grants.text")}</p>
      {grants.length + limited.length > 0 ? (
        <ul className="grant-list">
          {limited.map((h, i) => (
            <li key={`held-${i}`} className="grant-item" data-held="true">
              <span className="grant-role">{roleLabel(h.role)}</span>
              <GrantLimitsText limits={h.limits!} names={names} />
              <span className="role-source">{h.sourceName ?? h.source}</span>
            </li>
          ))}
          {grants.map((g, i) => (
            <li key={`own-${i}`} className="grant-item" data-testid="grant-item">
              <span className="grant-role">{roleLabel(g.role)}</span>
              <GrantLimitsText limits={g} names={names} />
              <Button size="sm" onPress={() => onChange(grants.filter((x) => !sameGrant(x, g)))} isDisabled={disabled} data-testid="grant-remove">
                {t("grants.remove")}
              </Button>
            </li>
          ))}
        </ul>
      ) : (
        <p className="muted">{t("grants.none")}</p>
      )}
      <fieldset className="grant-form" disabled={disabled}>
        <legend className="field-label">{t("grants.add")}</legend>
        <div className="grant-form-row">
          <SelectField label={t("grants.role")} value={role} options={roles.map((r) => ({ id: r.name, label: roleLabel(r.name) }))} onChange={setRole} isDisabled={disabled} />
          <SelectField
            label={t("grants.site")}
            value={site}
            options={siteOptions}
            onChange={(s) => {
              setSite(s);
              setSubtree("");
              setLocales([]);
            }}
            isDisabled={disabled}
          />
          {site ? <SelectField label={t("grants.subtree")} value={subtree} options={pageOptions} onChange={setSubtree} isDisabled={disabled} /> : null}
        </div>
        <fieldset className="grant-choices">
          <legend className="field-label">{t("grants.typesLabel")}</legend>
          <p className="field-description">{t("grants.typesText")}</p>
          <ul className="grant-choice-list">
            {typeChoices.map((ty) => (
              <li key={ty.key}>
                <CheckboxField isSelected={types.includes(ty.key)} onChange={(on) => setTypes(toggle(types, ty.key, on))} isDisabled={disabled}>
                  {typeLabel(model, ty.key)}
                </CheckboxField>
              </li>
            ))}
          </ul>
        </fieldset>
        <fieldset className="grant-choices">
          <legend className="field-label">{t("grants.localesLabel")}</legend>
          <ul className="grant-choice-list">
            {siteLocales.map((l) => (
              <li key={l}>
                <CheckboxField isSelected={locales.includes(l)} onChange={(on) => setLocales(toggle(locales, l, on))} isDisabled={disabled}>
                  {i18n.languageName(l)}
                </CheckboxField>
              </li>
            ))}
          </ul>
        </fieldset>
        <CheckboxField isSelected={own} onChange={setOwn} isDisabled={disabled}>
          {t("grants.ownLabel")}
        </CheckboxField>
        <div className="buttons">
          <Button icon="plus" onPress={add} isDisabled={disabled || role === "" || !(site || types.length > 0 || locales.length > 0 || own)} data-testid="grant-add">
            {t("grants.addButton")}
          </Button>
        </div>
      </fieldset>
    </section>
  );
}
