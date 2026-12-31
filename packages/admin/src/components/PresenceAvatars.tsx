// Who else is at an entry now, as avatars with their names in words (docs/spec/13-admin.md#presence).
import { usePresence, usePresent, type Holding } from "../live/presence.js";
import { useI18n } from "../i18n/i18n.js";
import type { ActorLike } from "../model/review.js";
import { Icon } from "./icons.js";
import { initials } from "./PersonMenu.js";

/** A lease as a list's row or a tree's page has it. */
export interface LeaseLike {
  layer: string | null;
  /** Null for the whole part. */
  field?: string | null;
  actor: ActorLike & { kind: "user" | "service" | "system"; client: string | null };
  name: string | null;
}

/** How many avatars fit in a row. */
const SHOWN = 3;

/**
 * Everyone else with the entry open in an editing form, the agents that wrote to it in the last minute, and whoever holds all of it
 * by a lease (an API client says nothing of its presence). Nothing where there is nobody.
 */
export function PresenceAvatars({ entry, leases }: { entry: string; leases?: readonly LeaseLike[] | undefined }) {
  const present = usePresence(entry);
  const whole = (leases ?? []).filter((l) => (l.field ?? null) === null).map((l) => ({ actor: l.actor, name: l.name, changeset: l.layer }));
  const holdings = [...present, ...whole];
  return holdings.length === 0 ? null : <Avatars holdings={holdings} />;
}

function Avatars({ holdings }: { holdings: readonly Holding[] }) {
  const i18n = useI18n();
  const people = usePresent(holdings);
  if (people.length === 0) return null;
  const label = i18n.t("content.editing", { names: i18n.list(people.map((p) => p.name)) });
  return (
    <span className="presence-avatars" title={label} data-testid="presence-avatars">
      {people.slice(0, SHOWN).map((p) =>
        p.agent ? (
          // An agent: its spark, never a colour of its own (its name is in the words).
          <span key={p.key} className="avatar avatar-sm avatar-agent" aria-hidden="true">
            <Icon name="spark" />
          </span>
        ) : (
          <span key={p.key} className="avatar avatar-sm" aria-hidden="true">
            {initials(p.name)}
          </span>
        ),
      )}
      {people.length > SHOWN ? (
        <span className="avatar avatar-sm avatar-more" aria-hidden="true">
          +{people.length - SHOWN}
        </span>
      ) : null}
      <span className="visually-hidden">{label}</span>
    </span>
  );
}
