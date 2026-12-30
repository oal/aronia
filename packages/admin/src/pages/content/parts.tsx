// Small pieces the tree and the lists share: each locale's status in a few letters, who has a form open, and New in the bar.
import { useContext, type Ref } from "react";
import { throughAgent, useAdminClient, useIsMe } from "../../app.js";
import { initials } from "../../components/PersonMenu.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { actorName, actorWithClient } from "../../model/review.js";
import { ShellContext } from "../../components/frame.js";
import { Icon } from "../../components/icons.js";
import { Button } from "../../components/ui.js";

type Status = "unpublished" | "published" | "changed";

const STATUS_KEYS: { readonly [S in Status]: PlainKey } = { unpublished: "status.unpublished", published: "status.published", changed: "status.changed" };

/**
 * An entry's status per locale, compact: a locale code (or a dot for a type without variants) toned by its status, with
 * the language and status in words for assistive technology and on hover.
 */
export function LocaleStatuses({ statuses, fallback }: { statuses: readonly { locale: string | null; status: Status }[] | undefined; fallback: Status }) {
  const i18n = useI18n();
  const { t } = i18n;
  const list = statuses && statuses.length > 0 ? statuses : [{ locale: null, status: fallback }];
  return (
    <span className="locale-statuses">
      {list.map((s) => {
        const words = s.locale ? `${i18n.languageName(s.locale)}: ${t(STATUS_KEYS[s.status])}` : t(STATUS_KEYS[s.status]);
        return (
          <span key={s.locale ?? "-"} className={`locale-status locale-status-${s.status}`} title={words}>
            <span aria-hidden="true">{s.locale ? s.locale.toUpperCase() : t(STATUS_KEYS[s.status])}</span>
            <span className="visually-hidden">{words}</span>
          </span>
        );
      })}
    </span>
  );
}

export interface LeaseLike {
  locale: string | null;
  layer: string | null;
  actor: { kind: string; id: string; client: string | null };
  name: string | null;
}

/**
 * Who else has a form open on the entry (its live edit leases), as avatars with their names in words: the person's own
 * forms in this admin aren't shown (an agent acting for them is).
 */
export function LeaseAvatars({ leases }: { leases: readonly LeaseLike[] | undefined }) {
  const i18n = useI18n();
  const { t } = i18n;
  const isMe = useIsMe();
  const adminClient = useAdminClient();
  const others = (leases ?? []).filter((l) => !isMe(l.actor));
  if (others.length === 0) return null;
  // One avatar per person (an agent apart from the person it works for), whatever locales and layers they have open.
  const people = new Map<string, LeaseLike>();
  for (const lease of others) if (!people.has(`${lease.actor.id}|${lease.actor.client ?? ""}`)) people.set(`${lease.actor.id}|${lease.actor.client ?? ""}`, lease);
  const holders = [...people.values()].map((l) => ({ agent: throughAgent(l.actor, adminClient), name: actorWithClient({ ...l.actor, name: l.name }, { t }, adminClient) }));
  const names = holders.map((h) => h.name);
  const label = t("content.editing", { names: i18n.list(names) });
  return (
    <span className="lease-avatars" title={label} data-testid="lease-avatars">
      {holders.slice(0, 3).map((holder, i) =>
        holder.agent ? (
          // An agent: its spark, never a colour of its own (its name is in the words).
          <span key={i} className="avatar avatar-sm avatar-agent" aria-hidden="true">
            <Icon name="spark" />
          </span>
        ) : (
          <span key={i} className="avatar avatar-sm" aria-hidden="true">
            {initials(holder.name)}
          </span>
        ),
      )}
      {names.length > 3 ? (
        <span className="avatar avatar-sm avatar-more" aria-hidden="true">
          +{names.length - 3}
        </span>
      ) : null}
      <span className="visually-hidden">{label}</span>
    </span>
  );
}

/**
 * A type's label as a noun inside a sentence ("New landing page", "Opprett artikkel"): its first letter in lower case,
 * unless the label is an acronym or a name written in capitals ("FAQ").
 */
export function asNoun(label: string): string {
  const [first, second] = [...label];
  if (first === undefined || second === undefined || second.toLowerCase() !== second || second.toUpperCase() === second) return label;
  return first.toLowerCase() + label.slice(first.length);
}

/** A list's main action in the bar: New article; a phone's bar says New. */
export function NewInBar({ ref, label, onPress, isDisabled }: { ref?: Ref<HTMLButtonElement>; label: string; onPress: () => void; isDisabled?: boolean }) {
  const { t } = useI18n();
  const { panel } = useContext(ShellContext);
  return (
    <Button
      ref={ref}
      variant="primary"
      icon="plus"
      isDisabled={isDisabled ?? false}
      onPress={() => {
        panel.picked();
        onPress();
      }}
      data-testid="bar-new"
    >
      <span className="bar-long">{label}</span>
      <span className="bar-short" aria-hidden="true">
        {t("content.list.new")}
      </span>
    </Button>
  );
}
