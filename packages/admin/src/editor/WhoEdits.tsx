// Who else is editing some entries now (docs/spec/13-admin.md#edit-leases), a line for each person, for where the core warns that
// somebody is (`leasedBy`). The warning's own sentence is the API's, in English and with UTC times, so the leases are read again.
import { useQueries, useQuery } from "@tanstack/react-query";
import { useMemo } from "react";
import { useAdminClient, useApp, useIsMe } from "../app.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, readForm } from "../model/form.js";
import { holderName } from "./lease.js";
import type { Sys } from "./session.js";

type Held = NonNullable<Sys["leases"]>[number];

/** `locales`: the languages it is about, where it isn't all of them; `layers`: where the edits that count are, a changeset's id or null for the shared draft. */
export function WhoEdits({ entries, layers }: { entries: readonly { readonly id: string; readonly title: string; readonly locales?: readonly string[] }[]; layers: readonly (string | null)[] }) {
  const { t, lang, languageName } = useI18n();
  const { api } = useApp();
  const isMe = useIsMe();
  const adminClient = useAdminClient();
  const changeset = layers.find((layer) => layer !== null) ?? null;
  const reads = useQueries({
    queries: entries.map(({ id }) => ({
      queryKey: ["entry-leases", id, changeset],
      queryFn: async () => {
        const { type, sys } = await api.call("entries.get", { entry: id, ...(changeset ? { changeset } : {}) });
        return { type, leases: sys.leases ?? [] };
      },
      staleTime: 0,
      gcTime: 0,
      retry: false,
    })),
  });
  // A claim names its field, by the label the form has for it.
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000, enabled: reads.some((r) => r.data?.leases.some((l) => l.field)) });
  const model = useMemo(() => (schema.data ? readForm(schema.data.manifest, lang) : null), [schema.data, lang]);
  const fieldWords = (type: string | null, field: string) => {
    const def = type === null ? undefined : model?.types.get(type)?.fields.find((f) => f.key === field);
    return model && type !== null && def ? fieldLabel(model, { type }, def, builtInLabel(t)) : field;
  };
  return entries.map(({ id, title, locales }, i) => {
    const read = reads[i]!;
    if (read.isPending) return null;
    const held = (read.data?.leases ?? []).filter((l: Held) => layers.includes(l.layer ?? null) && (locales === undefined || l.locale === null || locales.includes(l.locale)) && !isMe(l.actor));
    // They stopped meanwhile, or it can't be read: the core said that somebody is.
    if (held.length === 0) return <p key={id}>{t("lease.now", { name: t("lease.someone"), title })}</p>;
    return held.map((l) => {
      const name = holderName(l, t, adminClient);
      const field = l.field ? fieldWords(read.data?.type ?? null, l.field) : null;
      const language = l.locale === null ? null : languageName(l.locale, true);
      return <p key={`${id} ${l.actor.id} ${l.actor.client ?? ""} ${l.locale ?? ""} ${l.layer ?? ""} ${l.field ?? ""}`}>
          {field !== null ? (language === null ? t("lease.now.field", { name, field, title }) : t("lease.now.fieldIn", { name, field, title, language })) : language === null ? t("lease.now", { name, title }) : t("lease.now.in", { name, title, language })}
        </p>;
    });
  });
}
