// Small pieces the tree and the lists share: each locale's status in a few letters, and New in the bar.
import type { Ref } from "react";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { BarAction } from "../../components/DocumentPage.js";
import { Icon } from "../../components/icons.js";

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
  return <BarAction {...(ref ? { ref } : {})} icon="plus" label={label} short={t("content.list.new")} onPress={onPress} isDisabled={isDisabled ?? false} testId="bar-new" />;
}
