// The open form's edit lease (docs/spec/13-admin.md#edit-leases): taken when the form opens, renewed every 30 seconds
// while the tab is visible, released when it closes, unless another tab of this browser still has the same form open
// (the same person's tabs share one lease; a BroadcastChannel tells the tabs about each other). When someone else holds
// it the form says who and offers to take over; when it is taken from this form, the form says so and turns read-only
// until it is taken back. The core decides who holds it; this only asks and shows the answer.
import { useCallback, useEffect, useRef, useState } from "react";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { throughAgent } from "../app.js";
import type { I18n } from "../i18n/i18n.js";
import { actorName } from "../model/review.js";
import type { EditorTarget, Sys } from "./session.js";

export type Lease = AuthoringResult<"drafts.lease">["lease"];

/** Who holds a lease, in words (a person, or the agent they work through). */
export function holderName(lease: Pick<Lease, "name" | "actor">, t: I18n["t"], adminClient: string | null): string {
  const who = actorName({ ...lease.actor, name: lease.name ?? null }, { t });
  return throughAgent(lease.actor, adminClient) ? t("people.throughAgent", { who }) : who;
}

/** The leases others hold on the part a form writes, as the entry was read (the person's own in this admin aside). */
export function othersLeases(leases: Sys["leases"], target: EditorTarget, user: string | null, adminClient: string | null): NonNullable<Sys["leases"]> {
  return (leases ?? []).filter(
    (l) => !(l.actor.id === user && !throughAgent(l.actor, adminClient)) && (l.locale === null || l.locale === target.locale) && (l.layer ?? null) === target.changeset,
  );
}

export interface LeaseState {
  /** `mine`: held by this person; `other`: someone else holds it; `takenOver`: taken from this person; `pending` before the first answer. */
  status: "pending" | "mine" | "other" | "takenOver" | "unavailable";
  holder: Lease | null;
}

/** How often to renew when the host doesn't say (it answers `renewAfter`). */
const DEFAULT_RENEW_S = 30;

/** Releases a lease as the page goes away: a request that outlives the page (`keepalive`), with the session's token. */
export type Releaser = (target: EditorTarget) => void;

type PresenceMessage = { kind: "open" | "here" | "close"; key: string; tab: string };

/**
 * Which forms this browser's other tabs have open (by entry, locale and layer), so closing one tab doesn't release the
 * lease the others still edit under. A tab that goes away without saying so (a crash) leaves the others thinking it is
 * still open: they then don't release, and the lease lapses two minutes after its last renewal, as it would anyway.
 * Without BroadcastChannel every tab releases.
 */
export class TabPresence {
  private readonly tab = Math.random().toString(36).slice(2);
  private readonly mine = new Map<string, number>();
  private readonly others = new Map<string, Set<string>>();
  private readonly channel: BroadcastChannel | null;

  constructor() {
    let channel: BroadcastChannel | null = null;
    try {
      channel = typeof BroadcastChannel === "function" ? new BroadcastChannel("aronia-admin-leases") : null;
      if (channel) channel.onmessage = (event: MessageEvent<PresenceMessage>) => this.receive(event.data);
    } catch {
      channel = null;
    }
    this.channel = channel;
  }

  private post(message: PresenceMessage): void {
    try {
      this.channel?.postMessage(message);
    } catch {
      // Nothing else hears it: this tab releases as if alone.
    }
  }

  private receive(message: PresenceMessage | null | undefined): void {
    if (!message || typeof message.key !== "string" || typeof message.tab !== "string" || message.tab === this.tab) return;
    const set = this.others.get(message.key) ?? new Set<string>();
    if (message.kind === "close") set.delete(message.tab);
    else set.add(message.tab);
    this.others.set(message.key, set);
    if (message.kind === "open" && this.mine.has(message.key)) this.post({ kind: "here", key: message.key, tab: this.tab });
  }

  open(key: string): void {
    this.mine.set(key, (this.mine.get(key) ?? 0) + 1);
    this.post({ kind: "open", key, tab: this.tab });
  }

  close(key: string): void {
    const n = (this.mine.get(key) ?? 1) - 1;
    if (n > 0) this.mine.set(key, n);
    else {
      this.mine.delete(key);
      this.post({ kind: "close", key, tab: this.tab });
    }
  }

  /** Whether another tab (or another form in this one) has this form open. */
  shared(key: string): boolean {
    return (this.others.get(key)?.size ?? 0) > 0 || (this.mine.get(key) ?? 0) > 1;
  }
}

let presence: TabPresence | null = null;
function tabs(): TabPresence {
  presence ??= new TabPresence();
  return presence;
}

export function useLease(api: AuthoringClient, target: EditorTarget | null, release: Releaser): LeaseState & { takeOver: () => Promise<void> } {
  const [state, setState] = useState<LeaseState>({ status: "pending", holder: null });
  const renewAfter = useRef(DEFAULT_RENEW_S);
  const held = useRef(false);
  const key = target ? `${target.entry}|${target.locale ?? ""}|${target.changeset ?? ""}` : null;

  const ask = useCallback(
    async (takeOver: boolean) => {
      if (!target) return;
      try {
        const answer = await api.call("drafts.lease", {
          entry: target.entry,
          locale: target.locale,
          ...(target.changeset ? { changeset: target.changeset } : { target: "shared" }),
          ...(takeOver ? { takeOver: true } : {}),
        });
        renewAfter.current = answer.renewAfter > 0 ? answer.renewAfter : DEFAULT_RENEW_S;
        held.current = answer.held;
        setState({ status: answer.held ? "mine" : answer.takenOver ? "takenOver" : "other", holder: answer.lease });
      } catch {
        // A lease is advisory: without an answer the form stays as it was and asks again at the next renewal.
        setState((s) => (s.status === "pending" ? { status: "unavailable", holder: null } : s));
      }
    },
    // The target is compared by its key.
    [api, key],
  );

  useEffect(() => {
    if (!target) return;
    let timer: ReturnType<typeof setTimeout> | undefined;
    let stopped = false;
    const tick = async () => {
      if (document.visibilityState !== "hidden") {
        // Someone else's lease is asked about too: it lapses, or the holder closes the form, and this form hears it.
        await ask(false);
      }
      if (!stopped) timer = setTimeout(() => void tick(), renewAfter.current * 1000);
    };
    tabs().open(key!);
    void tick();
    const onVisible = () => {
      if (document.visibilityState === "visible") {
        clearTimeout(timer);
        void tick();
      }
    };
    const onHide = () => {
      const shared = tabs().shared(key!);
      tabs().close(key!);
      if (held.current && !shared) release(target);
    };
    document.addEventListener("visibilitychange", onVisible);
    window.addEventListener("pagehide", onHide);
    return () => {
      stopped = true;
      clearTimeout(timer);
      document.removeEventListener("visibilitychange", onVisible);
      window.removeEventListener("pagehide", onHide);
      const shared = tabs().shared(key!);
      tabs().close(key!);
      if (held.current && !shared) {
        held.current = false;
        void api
          .call("drafts.releaseLease", { entry: target.entry, locale: target.locale, ...(target.changeset ? { changeset: target.changeset } : { target: "shared" }) })
          .catch(() => undefined);
      }
      setState({ status: "pending", holder: null });
    };
    // The target is compared by its key.
  }, [api, key, ask, release]);

  const takeOver = useCallback(() => ask(true), [ask]);
  return { ...state, takeOver };
}
