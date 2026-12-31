// Who else is editing some entries now (docs/spec/13-admin.md#edit-leases), a line for each person, for where the core warns that
// somebody is (`leasedBy`). The warning's own sentence is the API's, in English and with UTC times, so the leases are read again.
import { useQueries } from "@tanstack/react-query";
import { useAdminClient, useApp, useIsMe } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { holderName } from "./lease.js";
import type { Sys } from "./session.js";

type Held = NonNullable<Sys["leases"]>[number];

/** `locales`: the languages it is about, where it isn't all of them; `layers`: where the edits that count are, a changeset's id or null for the shared draft. */
export function WhoEdits({ entries, layers }: { entries: readonly { readonly id: string; readonly title: string; readonly locales?: readonly string[] }[]; layers: readonly (string | null)[] }) {
  const { t, languageName } = useI18n();
  const { api } = useApp();
  const isMe = useIsMe();
  const adminClient = useAdminClient();
  const changeset = layers.find((layer) => layer !== null) ?? null;
  const reads = useQueries({
    queries: entries.map(({ id }) => ({
      queryKey: ["entry-leases", id, changeset],
      queryFn: async () => (await api.call("entries.get", { entry: id, ...(changeset ? { changeset } : {}) })).sys.leases ?? [],
      staleTime: 0,
      gcTime: 0,
      retry: false,
    })),
  });
  return entries.map(({ id, title, locales }, i) => {
    const read = reads[i]!;
    if (read.isPending) return null;
    const held = (read.data ?? []).filter((l: Held) => layers.includes(l.layer ?? null) && (locales === undefined || l.locale === null || locales.includes(l.locale)) && !isMe(l.actor));
    // They stopped meanwhile, or it can't be read: the core said that somebody is.
    if (held.length === 0) return <p key={id}>{t("lease.now", { name: t("lease.someone"), title })}</p>;
    return held.map((l) => {
      const name = holderName(l, t, adminClient);
      return <p key={`${id} ${l.actor.id} ${l.actor.client ?? ""} ${l.locale ?? ""} ${l.layer ?? ""}`}>{l.locale === null ? t("lease.now", { name, title }) : t("lease.now.in", { name, title, language: languageName(l.locale, true) })}</p>;
    });
  });
}
