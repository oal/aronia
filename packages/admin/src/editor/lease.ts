// The open form's edit lease (docs/spec/13-admin.md#edit-leases): taken when the person starts to edit, renewed every 30 seconds
// while the tab is visible, released when they stop, unless another tab of this browser still has the same form open
// (the same person's tabs share one lease; a BroadcastChannel tells the tabs about each other). When someone else holds
// it the form says who and offers to take over; when it is taken from this form, the form says so and turns read-only
// until it is taken back (TakenOver.tsx). The core decides who holds it; this only asks and shows the answer.
import { useCallback, useEffect, useRef, useState } from "react";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { isPerson, throughAgent } from "../model/review.js";
import type { I18n } from "../i18n/i18n.js";
import { actorName } from "../model/review.js";
import type { EditorTarget, Sys } from "./session.js";

export type Lease = AuthoringResult<"drafts.lease">["lease"];

/** Who holds a lease, in words (a person, or the agent they work through). */
export function holderName(lease: Pick<Lease, "name" | "actor">, t: I18n["t"], adminClient: string | null): string {
  const who = actorName({ ...lease.actor, name: lease.name ?? null }, { t });
  return throughAgent(lease.actor, adminClient) ? t("people.throughAgent", { who }) : who;
}

/** The people these leases are held by, each once, as a list. */
export function namesOf(leases: readonly Pick<Lease, "name" | "actor">[], i18n: Pick<I18n, "t" | "list">, adminClient: string | null): string {
  return i18n.list([...new Set(leases.map((l) => holderName(l, i18n.t, adminClient)))]);
}

/** The leases others hold on the part a form writes, as the entry was read (the person's own in this admin aside). */
export function othersLeases(leases: Sys["leases"], target: EditorTarget, user: string | null, adminClient: string | null): NonNullable<Sys["leases"]> {
  return (leases ?? []).filter(
    (l) => !isPerson(l.actor, user, adminClient) && (l.locale === null || l.locale === target.locale) && (l.layer ?? null) === target.changeset,
  );
}

/** Whether a lease is on the whole part, not a claim on one field. */
export function isWhole(lease: Pick<Lease, "field">): boolean {
  return (lease.field ?? null) === null;
}

export interface LeaseState {
  /** `mine`: held by this person; `other`: someone else holds it; `takenOver`: taken from this person; `free`: nobody else has it any more, and words wait for the person's choice (`useLeased`); `arriving`: this person took it from `holder`, whose last words are waited for (`useLeased`); `pending` before the first answer. */
  status: "pending" | "mine" | "other" | "takenOver" | "free" | "arriving" | "unavailable";
  holder: Lease | null;
}

/** How often to renew when the host doesn't say (it answers `renewAfter`). */
const DEFAULT_RENEW_S = 30;

/** Releases a lease as the page goes away: a request that outlives the page (`keepalive`), with the session's token. */
export type Releaser = (target: EditorTarget & { /** The claim on this field, or the lease on the whole part. */ field?: string }) => void;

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

  constructor(name = "aronia-admin-leases") {
    let channel: BroadcastChannel | null = null;
    try {
      channel = typeof BroadcastChannel === "function" ? new BroadcastChannel(name) : null;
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

  /** Whether any tab has this form open now, this one included. */
  wanted(key: string): boolean {
    return (this.others.get(key)?.size ?? 0) > 0 || (this.mine.get(key) ?? 0) > 0;
  }

  /** Whether another tab (or another form in this one) has this form open. */
  shared(key: string): boolean {
    return (this.others.get(key)?.size ?? 0) > 0 || (this.mine.get(key) ?? 0) > 1;
  }
}

let presence: TabPresence | null = null;
/** The leases and claims this browser's tabs share. */
export function tabs(): TabPresence {
  presence ??= new TabPresence();
  return presence;
}

/** The releases on their way, by form: a lease asked for again meanwhile waits, so that it isn't the one released. */
const releasing = new Map<string, Promise<unknown>>();

/** One stretch of editing, from asking for the lease to giving it up. */
interface Stretch {
  /** Over: an answer that still comes changes nothing on the screen, and a lease it gives goes back at once. */
  over: boolean;
  held: boolean;
  /** How many calls are under way. */
  asking: number;
}

/**
 * The lease while `target` is set (the person edits). Without a target nothing is asked for, and `takeOver` is kept for when
 * there is one. What was last said of someone else's lease stays after that, until `forget`.
 */
export function useLease(api: AuthoringClient, target: EditorTarget | null, release: Releaser): LeaseState & { /** Whether the person edits, so that the lease is asked for. */ asks: boolean; /** Whether it was given, or null where it is asked for later. */ takeOver: () => Promise<boolean | null>; check: () => Promise<void>; forget: () => void } {
  const [state, setState] = useState<LeaseState>({ status: "pending", holder: null });
  const renewAfter = useRef(DEFAULT_RENEW_S);
  const current = useRef<Stretch | null>(null);
  const takeNext = useRef(false);
  const key = target ? `${target.entry}|${target.locale ?? ""}|${target.changeset ?? ""}` : null;

  const giveUp = useCallback(() => {
    if (!target || key === null) return;
    const done = api
      .call("drafts.releaseLease", { entry: target.entry, locale: target.locale, ...(target.changeset ? { changeset: target.changeset } : { target: "shared" }) })
      .catch(() => undefined)
      .finally(() => {
        if (releasing.get(key) === done) releasing.delete(key);
      });
    releasing.set(key, done);
    // The target is compared by its key.
  }, [api, key]);

  const ask = useCallback(
    async (takeOver: boolean): Promise<boolean> => {
      const stretch = current.current;
      if (!target || stretch === null || key === null) return false;
      stretch.asking++;
      try {
        await releasing.get(key);
        if (stretch.over) return false;
        const answer = await api.call("drafts.lease", {
          entry: target.entry,
          locale: target.locale,
          ...(target.changeset ? { changeset: target.changeset } : { target: "shared" }),
          ...(takeOver ? { takeOver: true } : {}),
        });
        renewAfter.current = answer.renewAfter > 0 ? answer.renewAfter : DEFAULT_RENEW_S;
        if (stretch.over) {
          if (answer.held && !tabs().wanted(key)) giveUp();
          return false;
        }
        stretch.held = answer.held;
        setState({ status: answer.held ? "mine" : answer.takenOver ? "takenOver" : "other", holder: answer.lease });
        return answer.held;
      } catch {
        // A lease is advisory: without an answer the form stays as it was and asks again at the next renewal.
        if (!stretch.over) setState((s) => (s.status === "pending" ? { status: "unavailable", holder: null } : s));
        return false;
      } finally {
        stretch.asking--;
      }
    },
    // The target is compared by its key.
    [api, key, giveUp],
  );

  useEffect(() => {
    if (!target) return;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const stretch: Stretch = { over: false, held: false, asking: 0 };
    current.current = stretch;
    const tick = async () => {
      if (document.visibilityState !== "hidden") {
        // Someone else's lease is asked about too: it lapses, or the holder closes the form, and this form hears it.
        const takeOver = takeNext.current;
        takeNext.current = false;
        await ask(takeOver);
      }
      if (!stretch.over) timer = setTimeout(() => void tick(), renewAfter.current * 1000);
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
      // One still asked for may be given after this page is gone.
      if ((stretch.held || stretch.asking > 0) && !shared) release(target);
    };
    // Someone may have taken over while there was no connection.
    document.addEventListener("visibilitychange", onVisible);
    window.addEventListener("online", onVisible);
    window.addEventListener("pagehide", onHide);
    return () => {
      stretch.over = true;
      if (current.current === stretch) current.current = null;
      clearTimeout(timer);
      document.removeEventListener("visibilitychange", onVisible);
      window.removeEventListener("online", onVisible);
      window.removeEventListener("pagehide", onHide);
      const shared = tabs().shared(key!);
      tabs().close(key!);
      if (stretch.held && !shared) giveUp();
      setState((s) => (s.status === "other" || s.status === "takenOver" ? s : { status: "pending", holder: null }));
    };
    // The target is compared by its key.
  }, [key, ask, giveUp, release]);

  const takeOver = useCallback(async () => {
    if (current.current !== null) return ask(true);
    takeNext.current = true;
    return null;
  }, [ask]);
  /** Asks now who has it, as something said that it may be someone else. */
  const check = useCallback(async () => void (await ask(false)), [ask]);
  const forget = useCallback(() => setState({ status: "pending", holder: null }), []);
  return { ...state, asks: target !== null, takeOver, check, forget };
}
