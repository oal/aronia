// Field claims (docs/spec/13-admin.md#field-claims): the open form claims a top-level field at the first change in it, renews the
// claim every 30 seconds, and gives it up when the person has left the field and what they wrote is saved, or when the form closes.
// A field someone else has claimed is read-only here, with their name and Take over; the rest of the form goes on. The core
// decides who has what: this asks, shows the answer, and tells the session which fields wait (`EditorSession.setClaimed`).
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { useAdminClient } from "../app.js";
import { useHints } from "../live/LiveProvider.js";
import { pathOf, topOf } from "../model/patch.js";
import { sameId } from "../model/review.js";
import { isWhole, othersLeases, tabs, useLease, type Lease, type LeaseState, type Releaser } from "./lease.js";
import { LEASED, type EditorSession, type EditorTarget } from "./session.js";
import { lastWordsOf, useLeased } from "./TakenOver.js";

/** How often the claims are renewed, when the host doesn't say (it answers `renewAfter`). */
const RENEW_S = 30;

const NONE: ReadonlyMap<string, Lease> = new Map();
const NO_FIELDS: ReadonlySet<string> = new Set();

/**
 * `other`: someone else has the field; `taken`: they took it from this form; `free`: they are done, and the person's words wait for
 * their choice; `arriving`: the person took it over, and the last words of `holder` are waited for.
 */
export interface Claim {
  status: "other" | "taken" | "free" | "arriving";
  holder: Lease;
}

export type Claims = ReadonlyMap<string, Claim>;

export const NO_CLAIMS: Claims = new Map();

interface Mine {
  held: boolean;
  /** Since when, by the host's clock. */
  since: string | null;
  /** The question under way: the next one waits for it. */
  asking: Promise<boolean> | null;
  /** Given up: an answer that still comes gives the claim back at once. */
  over: boolean;
}

const sameLease = (a: Lease | undefined, b: Lease) => a !== undefined && a.actor.id === b.actor.id && a.actor.client === b.actor.client && a.since === b.since && a.name === b.name;

/** The claims of one form in one layer, and what the host last said of everyone else's. */
export class ClaimKeeper {
  private readonly mine = new Map<string, Mine>();
  /** Someone else's claims, by field. */
  others: ReadonlyMap<string, Lease> = NONE;
  /** Fields that were taken from this form. */
  readonly lost = new Set<string>();
  /** Someone else's lease on the whole part, and whether it took a claim from this form. */
  whole: { lease: Lease; taken: boolean } | null = null;

  /** This form has the whole part now. */
  hasWhole(): void {
    if (this.whole === null) return;
    this.whole = null;
    this.changed();
  }

  /** When to renew, in seconds. */
  renewAfter = RENEW_S;
  private version = 0;
  private readonly listeners = new Set<() => void>();
  private readonly releasing = new Map<string, Promise<unknown>>();

  constructor(
    private readonly api: AuthoringClient,
    private readonly target: EditorTarget,
    private readonly release: Releaser,
  ) {}

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  getVersion = (): number => this.version;

  private changed(): void {
    this.version++;
    for (const listener of this.listeners) listener();
  }

  /** The fields claimed here, or asked for. */
  get fields(): readonly string[] {
    return [...this.mine.keys()];
  }

  isMine(field: string): boolean {
    return this.mine.get(field)?.held === true;
  }

  /** Since when a field is claimed here, by the host's clock. */
  since(field: string): string | null {
    return this.mine.get(field)?.since ?? null;
  }

  /** The answers under way, or null. */
  get asking(): Promise<unknown> | null {
    const all = [...this.mine.values()].flatMap((m) => (m.asking === null ? [] : [m.asking]));
    return all.length === 0 ? null : Promise.all(all);
  }

  private at(field: string | null) {
    const { entry, locale, changeset } = this.target;
    return { entry, locale, ...(changeset ? { changeset } : { target: "shared" }), ...(field === null ? {} : { field }) };
  }

  private key(field: string): string {
    return `${this.target.entry}|${this.target.locale ?? ""}|${this.target.changeset ?? ""}|${field}`;
  }

  /** Fields changed while this form had the whole part, or null when it doesn't. */
  private missed: Set<string> | null = null;

  /** This form takes the whole part. The host replaces a holder's own lease by the next one that overlaps it, so no field is asked for until `resume`. */
  pause(): void {
    this.missed ??= new Set();
  }

  /** The whole part is given up: claims what was claimed before it, and what was changed meanwhile where `still` says so. */
  resume(still: (field: string) => boolean): void {
    const missed = this.missed ?? NO_FIELDS;
    this.missed = null;
    void this.renew();
    this.claim([...missed].filter(still));
  }

  /** Claims these fields, those that aren't claimed or asked for yet. */
  claim(fields: Iterable<string>): void {
    if (this.missed !== null) {
      for (const field of fields) this.missed.add(field);
      return;
    }
    for (const field of fields) if (!this.mine.has(field) && !this.others.has(field)) void this.ask(field);
  }

  /** Asks for a field, or renews it. Whether it was given. */
  async ask(field: string, takeOver = false): Promise<boolean> {
    // While the form holds the whole part, asking for a field would replace that lease.
    if (this.missed !== null) return false;
    let mine = this.mine.get(field);
    if (mine === undefined) {
      mine = { held: false, since: null, asking: null, over: false };
      this.mine.set(field, mine);
      tabs().open(this.key(field));
    }
    const before = mine.asking;
    if (before !== null && !takeOver) return before;
    const asking = this.askNow(field, mine, takeOver, before).finally(() => {
      if (mine.asking === asking) mine.asking = null;
    });
    mine.asking = asking;
    return asking;
  }

  private async askNow(field: string, mine: Mine, takeOver: boolean, before: Promise<unknown> | null): Promise<boolean> {
    try {
      await before;
      await this.releasing.get(field);
      if (mine.over) return false;
      const answer = await this.api.call("drafts.lease", { ...this.at(field), ...(takeOver ? { takeOver: true } : {}) });
      if (answer.renewAfter > 0) this.renewAfter = answer.renewAfter;
      if (mine.over) {
        if (answer.held && !tabs().wanted(this.key(field))) this.giveUp(field);
        return false;
      }
      if (answer.held) {
        const news = !mine.held || this.others.has(field) || this.lost.has(field);
        mine.held = true;
        mine.since = answer.lease?.since ?? null;
        this.lost.delete(field);
        if (this.others.has(field)) this.others = new Map([...this.others].filter(([other]) => other !== field));
        if (news) this.changed();
        return true;
      }
      const taken = answer.takenOver || mine.held;
      this.drop(field);
      const others = new Map(this.others);
      for (const lease of [answer.lease, ...(answer.others ?? [])]) {
        if (isWhole(lease)) this.whole = { lease, taken };
        else others.set(lease.field ?? field, lease);
      }
      this.others = others;
      if (taken && others.has(field)) this.lost.add(field);
      this.changed();
      return false;
    } catch {
      // A claim is advisory: without an answer the field stays editable, and the next renewal asks again.
      return false;
    }
  }

  private drop(field: string): void {
    const mine = this.mine.get(field);
    if (mine === undefined) return;
    mine.over = true;
    this.mine.delete(field);
    tabs().close(this.key(field));
  }

  private giveUp(field: string): void {
    const done = this.api
      .call("drafts.releaseLease", this.at(field))
      .catch(() => undefined)
      .finally(() => {
        if (this.releasing.get(field) === done) this.releasing.delete(field);
      });
    this.releasing.set(field, done);
  }

  /** Gives a field up, unless another tab of this browser still writes in it. */
  leave(field: string): void {
    const mine = this.mine.get(field);
    if (mine === undefined) return;
    const shared = tabs().shared(this.key(field));
    this.drop(field);
    if (mine.held && !shared) this.giveUp(field);
  }

  leaveAll(): void {
    for (const field of this.fields) this.leave(field);
  }

  /** The page goes away: requests that outlive it give the claims up. */
  exit(): void {
    for (const [field, mine] of this.mine) {
      // One still asked for may be given after this page is gone.
      if ((mine.held || mine.asking !== null) && !tabs().shared(this.key(field))) this.release({ ...this.target, field });
    }
  }

  async renew(): Promise<void> {
    if (this.missed !== null) return;
    await Promise.all(this.fields.map((field) => this.ask(field)));
  }

  /** What a read of the entry says of everyone else's leases. One that names a field claimed here may be older than the claim, so that is asked. */
  read(leases: readonly Lease[], whole: Lease | null): void {
    // (So does one that says that someone has the whole part.)
    if (whole !== null && this.fields.some((field) => this.isMine(field))) {
      void this.renew();
      whole = this.whole?.lease ?? null;
    }
    const others = new Map<string, Lease>();
    for (const lease of leases) {
      const field = lease.field ?? null;
      if (field === null) continue;
      if (this.mine.has(field)) {
        if (this.isMine(field)) void this.ask(field);
        continue;
      }
      const before = this.others.get(field);
      others.set(field, sameLease(before, lease) ? before! : lease);
    }
    const same = others.size === this.others.size && [...others].every(([field, lease]) => this.others.get(field) === lease);
    const sameWhole = whole === null ? this.whole === null : sameLease(this.whole?.lease, whole);
    if (same && sameWhole) return;
    for (const field of [...this.lost]) if (!others.has(field)) this.lost.delete(field);
    if (!same) this.others = others;
    if (!sameWhole) this.whole = whole === null ? null : { lease: whole, taken: false };
    this.changed();
  }
}

/** Somebody has a field while something needs all of the form: whose they are. */
export type WholeResult = { done: true } | { done: false; others: readonly Lease[] };

export interface FormClaims {
  /** The fields that are someone else's, or wait for the person's choice. The same object while nothing changes. */
  claims: Claims;
  /** Takes a field over (or back), and waits for the last words there. */
  takeOver: (field: string) => Promise<void>;
  /** Someone else's lease on the whole part, as last heard. */
  whole: { lease: Lease; taken: boolean } | null;
  hasWhole: () => void;
  /**
   * Does something that writes all of the form: takes the lease on the whole part, does it, waits until it is saved, and gives the
   * lease up. When others have claims nothing is done, and the answer says whose they are.
   */
  withWhole: (action: () => unknown, takeOver?: boolean) => Promise<WholeResult>;
  /** Asks for the claims of this form again. */
  renew: () => Promise<void>;
}

export function useClaims(api: AuthoringClient, session: EditorSession, editing: boolean, release: Releaser, fieldAt: (at: Element) => string | null): FormClaims {
  const adminClient = useAdminClient();
  const { target, sys } = session;
  const { entry, locale, changeset } = target;
  // (The session's target is another object after every move: compared by what it names.)
  const keeper = useMemo(() => new ClaimKeeper(api, { entry, locale, changeset }, release), [api, entry, locale, changeset, release]);
  useSyncExternalStore(keeper.subscribe, keeper.getVersion, keeper.getVersion);
  const where = useRef(fieldAt);
  where.current = fieldAt;
  /** Fields taken over that the person hasn't gone into yet. */
  const awaited = useRef(new Set<string>());
  const [arriving, setArriving] = useState<ReadonlyMap<string, Lease>>(NONE);
  const coming = useRef(arriving);
  coming.current = arriving;
  const [chosen, setChosen] = useState<ReadonlySet<string>>(() => new Set());
  const waits = useRef(new Map<string, Claim>());

  /** The field the person is in, on the form or on the page. */
  const placeNow = useCallback((): string | null => {
    const at = document.activeElement;
    return session.placeOpen ?? (at === null ? null : where.current(at));
  }, [session]);

  // The session asks here: which fields to claim, whether an answer is on its way, and what a read says of others' claims.
  useLayoutEffect(() => {
    session.onChanging = (fields) => keeper.claim(fields);
    session.claiming = () => keeper.asking;
    session.othersClaim = (now) => new Set(othersLeases(now.leases, session.target, session.me, adminClient).flatMap((l) => (isWhole(l) ? [] : [l.field!])));
    return () => {
      session.onChanging = null;
      session.claiming = null;
      session.othersClaim = null;
    };
  }, [session, keeper, adminClient]);

  // Every read of the entry says who has what.
  useEffect(() => {
    const leases = othersLeases(sys.leases, session.target, session.me, adminClient);
    keeper.read(leases, leases.find((l) => isWhole(l) && l.locale === session.target.locale) ?? null);
  }, [keeper, session, sys, adminClient]);

  // A write refused as someone else has the field: whose it is comes with the next read.
  const refused = session.buffer.held;
  useEffect(() => {
    const fields = new Set(refused.flatMap((h) => (h.refusal.reason === LEASED ? [topOf(pathOf(h.change))] : [])));
    if (![...fields].some((field) => !keeper.others.has(field))) return;
    for (const field of fields) if (keeper.isMine(field)) void keeper.ask(field);
    void session.reread();
  }, [keeper, session, refused]);

  // What is shown: someone else's fields, those on their way here, and those whose words wait for the person.
  const shown = useRef<Claims>(NO_CLAIMS);
  const next = new Map<string, Claim>();
  for (const [field, holder] of keeper.others) {
    if (arriving.has(field)) continue;
    next.set(field, { status: keeper.lost.has(field) ? "taken" : "other", holder });
  }
  for (const [field, holder] of arriving) next.set(field, { status: "arriving", holder });
  for (const [field, before] of waits.current) {
    if (next.has(field) || chosen.has(field) || !session.unsavedAt(field)) continue;
    next.set(field, { status: "free", holder: before.holder });
  }
  const same = next.size === shown.current.size && [...next].every(([field, c]) => shown.current.get(field)?.status === c.status && shown.current.get(field)?.holder === c.holder);
  if (!same) shown.current = next;
  const claims = shown.current;
  waits.current = new Map([...claims].filter(([, c]) => c.status !== "arriving"));

  // Once someone else has it again, what the person chose before is over.
  useEffect(() => {
    setChosen((was) => (![...was].some((field) => keeper.others.has(field) && !arriving.has(field)) ? was : new Set([...was].filter((field) => !keeper.others.has(field) || arriving.has(field)))));
  }, [keeper, claims, arriving]);

  // Before anything is drawn read-only: a text that turns read-only gives up the focus, which says where the person was.
  useLayoutEffect(() => {
    session.setClaimed(new Map([...claims].map(([field, c]) => [field, c.holder])), session.typed ? placeNow() : null);
  }, [session, claims, placeNow]);

  /** Gives up what the person has left, once it is saved. */
  const settle = useCallback(
    (moved: boolean) => {
      const place = placeNow();
      const here = place === null ? null : topOf(place);
      // Gone into a field since: the one taken over is left as any other from now on.
      if (moved && here !== null) for (const field of awaited.current) if (!coming.current.has(field)) awaited.current.delete(field);
      for (const field of keeper.fields) {
        if (field === here || awaited.current.has(field)) continue;
        if (!session.unsavedAt(field)) keeper.leave(field);
        // (Not for a menu or a dialog on the way: that is saved a moment later anyway. And what didn't arrive is tried again in its own time.)
        else if (moved && here !== null && session.dirty && session.state !== "unsaved") void session.flush();
      }
    },
    [keeper, session, placeNow],
  );
  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | undefined;
    const onMove = () => {
      clearTimeout(timer);
      // Once the focus is where it goes, and what the field writes as it is left is in.
      timer = setTimeout(() => settle(true), 0);
    };
    document.addEventListener("focusin", onMove);
    document.addEventListener("focusout", onMove);
    return () => {
      clearTimeout(timer);
      document.removeEventListener("focusin", onMove);
      document.removeEventListener("focusout", onMove);
    };
  }, [settle]);
  const { version } = session;
  useEffect(() => settle(false), [settle, version]);

  const { renewAfter } = keeper;
  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | undefined;
    let over = false;
    const renew = async () => {
      clearTimeout(timer);
      if (document.visibilityState !== "hidden") await keeper.renew();
      wait();
    };
    const wait = () => {
      clearTimeout(timer);
      if (!over) timer = setTimeout(() => void renew(), renewAfter * 1000);
    };
    const onExit = () => keeper.exit();
    wait();
    document.addEventListener("visibilitychange", renew);
    // Someone may have taken over while there was no connection.
    window.addEventListener("online", renew);
    window.addEventListener("pagehide", onExit);
    return () => {
      over = true;
      clearTimeout(timer);
      document.removeEventListener("visibilitychange", renew);
      window.removeEventListener("online", renew);
      window.removeEventListener("pagehide", onExit);
    };
  }, [keeper, renewAfter]);

  // In another layer the form claims what it had claimed in the one it left: whoever took a field over keeps it there.
  const at = useRef({ keeper, session });
  useEffect(() => {
    const was = at.current;
    at.current = { keeper, session };
    if (editing && was.keeper !== keeper && was.session === session) keeper.claim(was.keeper.fields);
  }, [editing, keeper, session]);

  // The person stops editing, the form goes on in another layer, or it closes: what they wrote is sent first.
  useEffect(() => {
    if (!editing) return;
    return () => {
      awaited.current.clear();
      void session.flush().finally(() => keeper.leaveAll());
    };
  }, [editing, keeper, session]);

  useHints(
    (hint) => hint.kind === "ready" || (hint.kind === "claim" && sameId(hint.entry, entry) && sameId(hint.changeset, changeset) && (hint.locale === null || hint.locale === locale)),
    (hints) => {
      // A claim that isn't this form's: the read says whose it is.
      if (hints.length === 0 || hints.some((h) => h.kind !== "claim" || h.field === null || !keeper.isMine(h.field))) void session.reread();
      for (const h of hints) if (h.kind === "claim" && h.field !== null && keeper.isMine(h.field)) void keeper.ask(h.field);
    },
  );

  const over = useRef(false);
  useEffect(() => {
    over.current = false;
    return () => {
      over.current = true;
    };
  }, []);
  const takeOver = useCallback(
    async (field: string) => {
      const from = keeper.others.get(field);
      awaited.current.add(field);
      setChosen((was) => new Set([...was, field]));
      const wait = from !== undefined && !session.refusesOthers;
      // Shown until the last words came, so nobody writes over what is about to come.
      if (wait) setArriving((was) => new Map([...was, [field, from]]));
      const end = () => setArriving((was) => new Map([...was].filter(([other]) => other !== field)));
      const given = await keeper.ask(field, true);
      if (over.current) return;
      if (!given) {
        awaited.current.delete(field);
        // (Without an answer the field is the person's, as any other.)
        if (keeper.others.has(field)) setChosen((was) => new Set([...was].filter((other) => other !== field)));
        return end();
      }
      const since = keeper.since(field);
      if (wait && since !== null) await lastWordsOf(session, since, () => over.current || !keeper.isMine(field), true);
      if (over.current) return;
      end();
      // The button that took it over is gone: the keyboard goes on in the field.
      requestAnimationFrame(() => {
        if (document.activeElement !== null && document.activeElement !== document.body) return;
        document.querySelector<HTMLElement>(`.form-field[data-path="${CSS.escape(field)}"] :is(input, textarea, [contenteditable="true"], button):not([disabled])`)?.focus();
      });
    },
    [keeper, session],
  );

  const wholes = useRef(0);
  const withWhole = useCallback(
    async (action: () => unknown, take = false): Promise<WholeResult> => {
      const at = { entry, locale, ...(changeset ? { changeset } : { target: "shared" }) };
      let held = false;
      // (Two of them at once share the lease: the last one gives it up.)
      wholes.current++;
      keeper.pause();
      // A claim already asked for could land after the whole-part lease and replace it.
      await keeper.asking;
      const end = () => {
        wholes.current--;
        if (wholes.current > 0) return;
        const place = placeNow();
        keeper.resume((field) => (place !== null && topOf(place) === field) || session.unsavedAt(field));
      };
      try {
        const answer = await api.call("drafts.lease", { ...at, ...(take ? { takeOver: true } : {}) });
        if (!answer.held) {
          end();
          return { done: false, others: [...new Map([answer.lease, ...(answer.others ?? [])].map((l) => [`${l.actor.id}|${l.actor.client ?? ""}`, l])).values()] };
        }
        held = true;
      } catch {
        // A lease is advisory: without an answer the action goes on, and the write's own answer counts.
      }
      try {
        // Whoever was taken over from may have written meanwhile.
        if (take) await session.reread();
        await action();
        await session.flush();
      } finally {
        if (held && wholes.current === 1) await api.call("drafts.releaseLease", at).catch(() => undefined);
        end();
      }
      return { done: true };
    },
    [api, session, keeper, entry, locale, changeset, placeNow],
  );
  const hasWhole = useCallback(() => keeper.hasWhole(), [keeper]);
  const renew = useCallback(() => keeper.renew(), [keeper]);
  return { claims, takeOver, whole: keeper.whole, hasWhole, withWhole, renew };
}

export interface FormHold extends FormClaims {
  /** The whole form is read-only: someone else has all of it, or it is for another reason. */
  readOnly: boolean;
  /** Who has the whole part, as the form shows it. */
  lease: LeaseState;
  /** Takes the whole part over, or back. */
  takeOverAll: () => Promise<void>;
  /** Forgets who had the whole part, as the person stops editing. */
  forget: () => void;
}

/**
 * What a form may write, and who else writes there. Its fields are claimed one by one (`useClaims`). The lease on the whole part is
 * only asked for while someone else has it: an API client or an agent takes one, and taking over from it is over once its last words
 * are here. `may`: the person may write the entry at all; `otherwise`: the form is read-only for another reason.
 */
export function useFormHold({ api, session, editing, may, otherwise, release, fieldAt }: { api: AuthoringClient; session: EditorSession; editing: boolean; may: boolean; otherwise: boolean; release: Releaser; fieldAt: (at: Element) => string | null }): FormHold {
  const adminClient = useAdminClient();
  const form = useClaims(api, session, editing, release, fieldAt);
  const { whole, hasWhole, renew } = form;
  const { sys, target } = session;
  // Known without asking for the lease: the entry's reads say so.
  const holder = whole?.lease ?? othersLeases(sys.leases, target, session.me, adminClient).find((l) => isWhole(l) && l.locale === target.locale);
  const [wants, setWants] = useState(false);
  useEffect(() => {
    if (!editing) setWants(false);
    else if (holder !== undefined) setWants(true);
    // (Asked again only as something new is heard of it.)
  }, [editing, sys, whole]);
  const own = useLease(api, editing && wants ? target : null, release);
  const asked: LeaseState =
    own.status === "pending" && may && holder !== undefined ? { status: whole?.taken ? "takenOver" : "other", holder } : own.status === "other" && whole?.taken ? { status: "takenOver", holder: own.holder } : own;
  const { readOnly, lease, takeOver } = useLeased(session, { ...asked, asks: own.asks, check: own.check, takeOver: own.takeOver }, otherwise, fieldAt);
  useEffect(() => {
    if (own.status === "mine") hasWhole();
  }, [own.status, hasWhole]);
  // Nobody else has it and nothing waits for it: it is given up, and each field is claimed as it is changed.
  const idle = wants && own.status === "mine" && lease.status === "mine" && !session.takenOver && !session.dirty && !session.heldAt().some((h) => h.refusal.reason === LEASED);
  useEffect(() => {
    if (!idle) return;
    let still = true;
    void session.reread().then(() => {
      if (!still) return;
      setWants(false);
      // (The lease on all of it replaced this form's own claims.)
      void renew();
    });
    return () => {
      still = false;
    };
  }, [idle, session, renew]);
  const takeOverAll = useCallback(() => {
    setWants(true);
    return takeOver();
  }, [takeOver]);
  return { ...form, readOnly, lease, takeOverAll, forget: own.forget };
}
