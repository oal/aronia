// What won't show on the site once something is published (docs/spec/13-admin.md#publishing): each reference the core says will
// lead nowhere, and each picture without a description, by the names of the entries and the field. The core finds them; this only words them.
import { Link } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, type FormModel } from "../model/form.js";
import type { NotLive } from "../model/notLive.js";
import { builtInLabel } from "./fieldLabels.js";
import { Notice } from "./ui.js";

/** How many are named; the rest are counted. */
const SHOWN = 5;

export interface Named {
  title: string;
  type: string | null;
}

interface ListProps {
  items: readonly NotLive[];
  more?: boolean;
  named: (entry: string) => Named;
  model: FormModel;
  changeset: string | null;
  children?: ReactNode;
}

/** The label of the field a reference is in, or null when the model doesn't know it. */
export function fieldOfReference(model: FormModel, type: string | null, pointer: string, builtIn: ReturnType<typeof builtInLabel>): { key: string; label: string } | null {
  const key = pointer.startsWith("/fields/") ? pointer.split("/")[2] : undefined;
  if (key === undefined || type === null) return null;
  const field = model.types.get(type)?.fields.find((f) => f.key === key);
  return { key, label: field ? fieldLabel(model, { type }, field, builtIn) : key };
}

export function NotLiveNotice(props: ListProps) {
  const { t } = useI18n();
  return <TargetsNotice {...props} tone="warning" title={t("notLive.title")} testId="not-live" />;
}

/** A reminder that never stops anybody: the pictures that go on the site without a description (`pictureWithoutText`). */
export function WithoutTextNotice(props: Omit<ListProps, "children">) {
  const { t } = useI18n();
  return (
    <TargetsNotice {...props} tone="info" title={t("withoutText.title")} testId="without-text">
      <p className="notice-hint">{t("withoutText.hint")}</p>
    </TargetsNotice>
  );
}

function TargetsNotice({ items, more = false, named, model, changeset, children, tone, title, testId }: ListProps & { tone: "warning" | "info"; title: string; testId: string }) {
  const i18n = useI18n();
  const { t } = i18n;
  if (items.length === 0) return null;
  const layer = changeset === null ? {} : { changeset };
  return (
    <Notice tone={tone} title={title} testId={testId}>
      <ul className="problem-list">
        {items.slice(0, SHOWN).map((item) => {
          const field = fieldOfReference(model, named(item.entry).type, item.pointer, builtInLabel(t));
          const link = (entry: string, search: { field?: string; locale?: string } = {}) => (
            <Link to="/entries/$id" params={{ id: entry }} search={{ ...layer, ...search }} className="text-link">
              {named(entry).title}
            </Link>
          );
          const at = { target: link(item.target), entry: link(item.entry, { ...(field ? { field: field.key } : {}), ...(item.locales[0] ? { locale: item.locales[0] } : {}) }) };
          return (
            <li key={`${item.entry} ${item.target}`} data-target={item.target}>
              {field ? i18n.rich("notLive.inField", { ...at, field: field.label }) : i18n.rich("notLive.in", at)}
            </li>
          );
        })}
      </ul>
      {items.length > SHOWN || more ? <p>{items.length > SHOWN && !more ? t("notLive.more", { count: items.length - SHOWN }) : t("notLive.moreUnknown")}</p> : null}
      {children}
    </Notice>
  );
}
