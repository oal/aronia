// What publishing everything ticked would do, from one dry run of all of it (entries.publish, `with` the others). The core
// judges the entries together and says of each what it publishes, that it has nothing to, or its problems; nothing here
// decides what may go. Three things are read beside the dry run: each shared draft's revision (drafts.list), which a move
// into a changeset names, so an edit saved since is noticed; whether the person may write an entry they may not publish
// (entries.get), which asking for approval takes; and for an entry that needs another which isn't live, whether ticking that
// one would do, which a second dry run with it answers.
import { useCallback, useEffect, useRef, useState } from "react";
import { AroniaError, isAroniaError, type ProblemError } from "@aronia-cms/client";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, type Access } from "../../app.js";
import { endTimes, type EndTimed } from "../../model/publishUntil.js";
import { mayChangeSomewhere, rightsFor, writes } from "../../model/rights.js";
import { dryRun, fewAtATime, mayPass } from "./sharedMove.js";

export type PublishResult = AuthoringResult<"entries.publish">;
export interface PublishInput {
  entry: string;
  with: string[];
}

/** How the person can bring about an entry that another needs. */
export type Way =
  /** Its unpublished edits put it there: tick it too. */
  | { kind: "tick" }
  /** Its edits are in a changeset, where it may have a title that the shared draft doesn't. */
  | { kind: "changeset"; id: string; title: string; entryTitle: string | null }
  /** It has unpublished edits, which can't go out as they are. */
  | { kind: "stopped"; error: ProblemError }
  /** Nothing in the shared draft or a changeset would put it there. */
  | { kind: "nothing" };

/** An entry that must be live for this one to be (in these languages, when the core names them). */
export interface Need {
  target: string;
  locales: readonly string[];
  way: Way;
}

/** An entry's end times, and the language they were read in. */
export type Until = EndTimed & { locale: string | null };

/** One entry's part of the answer. */
export interface Part {
  /** What it publishes; null when it wouldn't, or when a problem of any of them kept the dry run from saying. */
  publishes: { changes: PublishResult["changes"]; published: NonNullable<PublishResult["published"]>; /** Its end times after it; null where the answer doesn't have them, for an entry `with` the first. */ until: Until | null } | null;
  /** It is the same as on the site. */
  nothing: boolean;
  /** Someone has to approve it first. */
  approval: boolean;
  problems: readonly ProblemError[];
  /** The whole refusal, when it is about this entry alone and may say more than its errors do. */
  refusal: AroniaError | null;
  needs: readonly Need[];
  /** It isn't live, and its edits left the shared draft for these changesets. */
  away: readonly { id: string; title: string }[];
  /** There is no such entry any more. */
  gone: boolean;
}

export type Answer =
  | {
      kind: "answered";
      input: PublishInput;
      parts: ReadonlyMap<string, Part>;
      /** The confirm token, when all of it can go. */
      token: string | null;
      /** A refusal that isn't about one of the entries (a scheduled changeset they would break, say). */
      refused: unknown;
      /** The shared drafts' revisions, where they are known. */
      revisions: ReadonlyMap<string, number | null>;
    }
  /** No answer, or one that says to try later: it says nothing about the entries. */
  | { kind: "failed"; error: unknown }
  /** What is typed in the open form isn't saved, so there is nothing to check yet. */
  | { kind: "unsaved" };

/** Whether an entry can't go out as it is. */
export const stopped = (part: Part | undefined): boolean => part !== undefined && (part.problems.length > 0 || part.needs.length > 0 || part.away.length > 0 || part.gone);

/** The entries a publish put on the site, as the core answered. */
export function wentLive(result: PublishResult, entry: string): string[] {
  return [...(result.published ? [entry] : []), ...(result.with ?? []).filter((w) => w.published).map((w) => w.entry)];
}

/** What a part shows, to say which entries changed since. */
const shown = (part: Part | undefined) =>
  JSON.stringify(part && [part.nothing, part.approval, part.problems, part.needs, part.away, part.gone, part.publishes && [part.publishes.changes, part.publishes.published.parts?.map((p) => p.locale), part.publishes.published.routes, part.publishes.until && endTimes(part.publishes.until, part.publishes.until.locale)]]);

/** A problem of another entry kept the dry run from saying anything of this one. */
const silent = (part: Part | undefined) => part !== undefined && !part.nothing && !part.approval && part.publishes === null && !stopped(part);

/** An entry that isn't what was shown. */
export interface Change {
  entry: string;
  /** Where it goes live now, when it wasn't edited and only its address is another: it was moved, or a page above it was. */
  addresses: readonly string[] | null;
}

/** The entries whose part of an answer isn't what an earlier one said, or whose shared draft was written since. */
export function changedSince(before: Answer, now: Answer): Change[] {
  if (before.kind !== "answered" || now.kind !== "answered") return [];
  return [...now.parts].flatMap(([entry, part]): Change[] => {
    const was = before.parts.get(entry);
    if (was === undefined) return [];
    const edited = before.revisions.get(entry) !== now.revisions.get(entry);
    if (!edited && (silent(part) || shown(was) === shown(part))) return [];
    const routes = part.publishes?.published.routes ?? [];
    const moved = !edited && was.publishes !== null && part.publishes !== null && routes.length > 0 && shown({ ...was, publishes: { ...was.publishes, published: { ...was.publishes.published, routes } } }) === shown(part);
    return [{ entry, addresses: moved ? routes.map((r) => r.path) : null }];
  });
}

type Drafts = AuthoringResult<"drafts.list">["items"];

const isNeed = (e: ProblemError) => (e.code === "requiredRefNotLive" || e.code === "parentNotLive") && e.target !== undefined;
/** Its fields' values are wrong or missing: the errors say it all, each at its field. */
const onlyFields = (error: AroniaError) => error.reason === "requiredMissing" || error.reason === "fieldInvalid";
const isRight = (e: ProblemError) => e.code === "approvalRequired" || e.code === "missingPermission";

class Asker {
  readonly #api: AuthoringClient;
  readonly #access: Access | undefined;
  readonly #read = new Map<string, Promise<Drafts | null>>();

  constructor(api: AuthoringClient, access: Access | undefined) {
    this.#api = api;
    this.#access = access;
  }

  async ask(entries: readonly string[]): Promise<Answer> {
    try {
      // Before the dry run: an edit saved between them makes the revision too old, never too new.
      const drafts = new Map(await fewAtATime(entries, async (e) => [e, await this.#drafts(e)] as const));
      const revisions = new Map([...drafts].map(([e, items]) => [e, revisionOf(items)]));
      const input: PublishInput = { entry: entries[0]!, with: entries.slice(1) };
      const { result, token, error } = await this.#try(input);
      if (result !== null) return { kind: "answered", input, parts: partsOf(input, result), token, refused: null, revisions };
      const only = entries.length === 1 ? { entry: entries[0]! } : {};
      const errors = error.fieldErrors.map((e) => ({ ...only, ...e })).filter((e) => e.entry !== undefined);
      const whole = errors.length === 0;
      if (whole && !isRight({ pointer: "", code: error.reason ?? "", message: "" })) return { kind: "answered", input, parts: new Map(), token: null, refused: error, revisions };
      const needs = await this.#needs(entries, errors.filter(isNeed));
      const parts = new Map(
        await fewAtATime(entries, async (entry): Promise<[string, Part]> => {
          const own = whole ? [{ pointer: "/entry", code: error.reason!, message: error.detail ?? error.title, entry }] : errors.filter((e) => e.entry === entry);
          if (own.some((e) => e.code === "entry")) return [entry, { publishes: null, nothing: false, approval: false, problems: [], refusal: null, needs: [], away: [], gone: true }];
          const denied = own.some((e) => e.code === "missingPermission");
          const mayAsk = denied && (await this.#mayWrite(entry));
          const items = drafts.get(entry);
          const isEmpty = items !== null && items !== undefined && sharedOf(items).length === 0;
          // The core reads a page that was never live and whose draft moved away as empty fields, which doesn't say where it went.
          const away = own.some((e) => e.code === "requiredMissing") && items ? awayIn(items) : [];
          if (away.length > 0) return [entry, { publishes: null, nothing: false, approval: false, problems: [], refusal: null, needs: [], away, gone: false }];
          return [
            entry,
            {
              publishes: null,
              nothing: own.length === 0 && isEmpty,
              approval: own.some((e) => e.code === "approvalRequired") || mayAsk,
              problems: own.filter((e) => !isNeed(e) && !(e.code === "approvalRequired") && !(e.code === "missingPermission" && mayAsk)),
              refusal: !whole && errors.every((e) => e.entry === entry && !isNeed(e) && !isRight(e)) && !onlyFields(error) ? error : null,
              needs: needs.get(entry) ?? [],
              away: [],
              gone: false,
            },
          ];
        }),
      );
      return { kind: "answered", input, parts, token: null, refused: null, revisions };
    } catch (error) {
      return { kind: "failed", error };
    }
  }

  async #try(input: PublishInput): Promise<{ result: PublishResult; token: string | null; error: null } | { result: null; token: null; error: AroniaError }> {
    try {
      return { ...(await dryRun((options) => this.#api.call("entries.publish", input, options))), error: null };
    } catch (error) {
      if (mayPass(error) || !isAroniaError(error)) throw error;
      return { result: null, token: null, error };
    }
  }

  /** An entry's drafts in every layer, or null when they can't be read. */
  #drafts(entry: string): Promise<Drafts | null> {
    const known = this.#read.get(entry);
    if (known !== undefined) return known;
    const read = (async () => {
      if (!mayRun(this.#access, "drafts.list")) return null;
      try {
        return (await this.#api.call("drafts.list", { entry })).items;
      } catch (error) {
        if (mayPass(error)) throw error;
        return null;
      }
    })();
    this.#read.set(entry, read);
    return read;
  }

  /** Whether the person may write an entry they may not publish. */
  async #mayWrite(entry: string): Promise<boolean> {
    try {
      const { type, sys } = await this.#api.call("entries.get", { entry });
      return mayChangeSomewhere(this.#access, sys.site, type) && writes(rightsFor(this.#access, sys.site, type, sys.rights));
    } catch (error) {
      if (mayPass(error)) throw error;
      return false;
    }
  }

  async #titleIn(entry: string, changeset: string): Promise<string | null> {
    try {
      return (await this.#api.call("entries.get", { entry, changeset })).sys.title;
    } catch (error) {
      if (mayPass(error)) throw error;
      return null;
    }
  }

  /** What each entry needs, and the way to each: a dry run with all of them says whether ticking it would do. */
  async #needs(entries: readonly string[], errors: readonly ProblemError[]): Promise<Map<string, Need[]>> {
    const missing = [...new Set(errors.map((e) => e.target!))];
    const extra = missing.filter((target) => !entries.includes(target));
    if (missing.length === 0) return new Map();
    const probed = extra.length === 0 ? [] : ((await this.#try({ entry: entries[0]!, with: [...entries.slice(1), ...extra] })).error?.fieldErrors ?? []);
    const drafts = new Map(await fewAtATime(missing, async (e) => [e, await this.#drafts(e)] as const));
    const wayTo = async (entry: string, target: string, locales: readonly string[]): Promise<Way> => {
      const items = drafts.get(target) ?? null;
      if (extra.includes(target) && (items === null || sharedOf(items).length > 0) && !probed.some((e) => e.entry === entry && e.target === target)) {
        const own = probed.filter((e) => e.entry === target && !isNeed(e) && e.code !== "approvalRequired");
        const stop = own.find((e) => e.code !== "missingPermission") ?? (own.length > 0 && !(await this.#mayWrite(target)) ? own[0] : undefined);
        if (stop === undefined) return { kind: "tick" };
        // Empty fields, because its edits moved into a changeset.
        if (stop.code !== "requiredMissing" || items === null || awayIn(items).length === 0) return { kind: "stopped", error: stop };
      }
      const held = items?.find((d) => d.changeset !== null && (d.locale === null || locales.length === 0 || locales.includes(d.locale)));
      return held?.changeset ? { kind: "changeset", id: held.changeset.id, title: held.changeset.title, entryTitle: await this.#titleIn(target, held.changeset.id) } : { kind: "nothing" };
    };
    const needs = new Map<string, Need[]>();
    for (const entry of entries) {
      const own = errors.filter((e) => e.entry === entry);
      for (const target of new Set(own.map((e) => e.target!))) {
        const locales = [...new Set(own.flatMap((e) => (e.target === target && e.locale ? [e.locale] : [])))];
        needs.set(entry, [...(needs.get(entry) ?? []), { target, locales, way: await wayTo(entry, target, locales) }]);
      }
    }
    return needs;
  }
}

/** The changesets that hold an entry's edits, when the shared draft holds none (what `hasDraftChanges` says of an entry). */
function awayIn(items: Drafts): { id: string; title: string }[] {
  if (sharedOf(items).some((d) => d.changedFields.length > 0)) return [];
  return [...new Map(items.flatMap((d) => (d.changeset ? [[d.changeset.id, { id: d.changeset.id, title: d.changeset.title }] as const] : []))).values()];
}

const sharedOf = (items: Drafts) => items.filter((d) => d.changeset === null);

function revisionOf(items: Drafts | null): number | null {
  const shared = sharedOf(items ?? []);
  return shared.length === 0 ? null : Math.max(...shared.map((d) => d.revision));
}

function partsOf(input: PublishInput, result: PublishResult): Map<string, Part> {
  const part = (changes: PublishResult["changes"], published: PublishResult["published"] | undefined, until: Until | null = null): Part => ({ publishes: published ? { changes, published, until } : null, nothing: !published, approval: false, problems: [], refusal: null, needs: [], away: [], gone: false });
  return new Map([[input.entry, part(result.changes, result.published, result.entry ? { ...result.entry.sys, locale: result.entry.locale } : null)], ...(result.with ?? []).map((w): [string, Part] => [w.entry, part(w.changes, w.published)])]);
}

/** Reads an entry's newest shared-draft revision again (null: not known). */
export async function revisionNow(api: AuthoringClient, entry: string): Promise<number | null> {
  return revisionOf((await api.call("drafts.list", { entry })).items);
}

export interface Checks {
  /** The latest answer; while another is on its way, of what was ticked before. */
  answer: Answer | null;
  checking: boolean;
  /** Asks about these entries: one question at a time, and the newest set once an answer is here. */
  ask: (entries: readonly string[]) => void;
  /** Reads everything anew, and answers with what the entries are now. */
  again: (entries: readonly string[]) => Promise<Answer>;
  unsaved: () => void;
  clear: () => void;
}

/** `before`: writes what the open form holds, and whether all of it is saved. */
export function useChecks(api: AuthoringClient, access: Access | undefined, before: () => Promise<boolean>): Checks {
  const [state, setState] = useState<{ answer: Answer | null; checking: boolean }>({ answer: null, checking: false });
  const live = useRef({ api, access, before });
  live.current = { api, access, before };
  const asker = useRef<Asker | null>(null);
  /** The entries asked about last, and how many times anything was. */
  const wanted = useRef<{ entries: readonly string[]; run: number }>({ entries: [], run: 0 });
  const running = useRef(false);

  const pump = useCallback(async () => {
    for (;;) {
      const { entries, run } = wanted.current;
      let answer: Answer | null = null;
      if (entries.length > 0) {
        try {
          answer = (await live.current.before()) ? await (asker.current ??= new Asker(live.current.api, live.current.access)).ask(entries) : { kind: "unsaved" };
        } catch (error) {
          answer = { kind: "failed", error };
        }
      }
      // What was read for an answer that didn't come is read again.
      if (answer?.kind === "failed") asker.current = null;
      if (wanted.current.run !== run) continue;
      running.current = false;
      setState({ answer, checking: false });
      return;
    }
  }, []);
  const ask = useCallback(
    (entries: readonly string[]) => {
      wanted.current = { entries: [...entries], run: wanted.current.run + 1 };
      setState((now) => ({ ...now, checking: entries.length > 0 }));
      if (running.current) return;
      running.current = true;
      void pump();
    },
    [pump],
  );
  const again = useCallback(async (entries: readonly string[]) => {
    const run = (wanted.current = { entries: [...entries], run: wanted.current.run + 1 }).run;
    asker.current = new Asker(live.current.api, live.current.access);
    const answer = await asker.current.ask(entries);
    if (wanted.current.run === run) setState({ answer, checking: false });
    return answer;
  }, []);
  const unsaved = useCallback(() => setState({ answer: { kind: "unsaved" }, checking: false }), []);
  const clear = useCallback(() => {
    wanted.current = { entries: [], run: wanted.current.run + 1 };
    asker.current = null;
    setState({ answer: null, checking: false });
  }, []);
  useEffect(() => clear, [clear]);
  return { ...state, ask, again, unsaved, clear };
}
