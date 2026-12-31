// What publishing everything ticked would do, from one dry run of all of it (entries.publish, `with` the others). The core
// judges the entries together and says of each what it publishes, that it has nothing to, or its problems; nothing here
// decides what may go. Three things are read beside the dry run: each shared draft's revision (drafts.list), which a move
// into a changeset names, so an edit saved since is noticed; whether the person may write an entry they may not publish
// (entries.get), which asking for approval takes, and what would stop the request (entries.validate); and for an entry that needs another which isn't live, whether ticking that
// one would do, which a second dry run with it answers. The same goes for what an entry refers to and won't be live, which the core
// only warns about: a picture the person uploaded goes along unless they leave it out, and anything else is named.
import { useCallback, useEffect, useRef, useState } from "react";
import { AroniaError, isAroniaError, type ProblemError } from "@aronia-cms/client";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, type Access } from "../../app.js";
import { notLiveIn, withoutTextIn, type NotLive } from "../../model/notLive.js";
import { refusesEnd } from "../../model/endTime.js";
import { endTimes, type EndTimed } from "../../model/publishUntil.js";
import { mayChangeSomewhere, rightsFor, writes } from "../../model/rights.js";
import { captureDryRun } from "../../confirmation.js";
import { fewAtATime, mayPass } from "./sharedMove.js";

export type PublishResult = AuthoringResult<"entries.publish">;
export interface PublishInput {
  entry: string;
  with: string[];
  /** The languages of the entry to publish; left out when all of its pending ones go. */
  locales?: string[];
  /** When the whole of `entry` is taken off the site again. */
  publishUntil?: string;
}

/** What a language's own dry run said: ready, whether it has something to publish, or the core's refusal. */
export interface LanguageCheck {
  ready: boolean;
  pending: boolean;
  error: AroniaError | null;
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

/** An entry that this one refers to and that won't be on the site: nothing is refused, but readers get nothing there. */
export interface Lack extends NotLive {
  type: string | null;
  way: Way;
  /** Who else edited it last, whom it takes a word with first. */
  by: Drafts[number]["updatedBy"] | null;
  /** It is on the site, and what isn't is its edits: a picture described in the form of the entry that uses it. */
  live: boolean;
  /** Publishing it takes an approval that nothing else ticked does. */
  asks: boolean;
  /** It goes with the entry, unless the person leaves it out: media with their own edits, which can go out as they are. */
  follows: boolean;
}

/** Media that goes out because entries need it. */
export interface Brought {
  target: string;
  type: string | null;
  by: readonly string[];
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
  /** What it refers to that won't be on the site. */
  lacks: readonly Lack[];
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
      /** The media that went along with what was asked about, each after an entry that needs it. */
      brought: readonly Brought[];
      /** The pictures shown without a description, which stop nothing. */
      withoutText: readonly NotLive[];
      /** The confirm token, when all of it can go. */
      token: string | null;
      /** A refusal that isn't about one of the entries (a scheduled changeset they would break, say). */
      refused: unknown;
      /** The shared drafts' revisions, where they are known. */
      revisions: ReadonlyMap<string, number | null>;
      /** Each language of the first entry, when languages were chosen: what its own dry run said. */
      languages?: ReadonlyMap<string, LanguageCheck>;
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
  JSON.stringify(part && [part.nothing, part.approval, part.problems, part.needs, part.lacks, part.away, part.gone, part.publishes && [part.publishes.changes, part.publishes.published.parts?.map((p) => p.locale), part.publishes.published.routes, part.publishes.until && endTimes(part.publishes.until, part.publishes.until.locale)]]);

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

type Tried = { result: PublishResult; token: string | null; error: null } | { result: null; token: null; error: AroniaError };
interface Head {
  type: string;
  mayWrite: boolean;
}

/** What is asked about: the entries the person ticked, and the media they left out that would go with them. */
export interface Question {
  entries: readonly string[];
  leftOut: ReadonlySet<string>;
  /** The first entry's languages, when each is asked about by itself (a matched list's publish). */
  languages?: readonly string[];
  /** The languages chosen to publish; left out: every one the dry runs find ready. */
  locales?: readonly string[];
  /** When the first of the entries is taken off the site again, all of it. */
  until?: string | null;
}
/** The pictures an open form has a session for, as its entry uses them now. */
export interface Used {
  entry: string;
  pictures: readonly string[];
}
const NOTHING: Question = { entries: [], leftOut: new Set() };

class Asker {
  readonly #api: AuthoringClient;
  readonly #access: Access | undefined;
  readonly #isMedia: (type: string) => boolean;
  readonly #used: Used;
  readonly #heads = new Map<string, Promise<Head | null>>();
  /** The dry run that asked whether what is missing would do, which is the answer when all of it goes along. */
  #probe: { entries: string; locales: string; tried: Tried } | null = null;
  readonly #read = new Map<string, Promise<Drafts | null>>();
  readonly #languageChecks = new Map<string, Promise<LanguageCheck>>();

  constructor(api: AuthoringClient, access: Access | undefined, isMedia: (type: string) => boolean, used: Used) {
    this.#used = used;
    this.#api = api;
    this.#access = access;
    this.#isMedia = isMedia;
  }

  /** Asks about these entries and the media that goes along with them, which may need more of it. */
  async ask({ entries, leftOut, languages, locales, until = null }: Question): Promise<Answer> {
    const brought = new Map<string, { target: string; type: string | null; by: string[] }>();
    for (;;) {
      const answer = await this.#askAbout([...entries, ...brought.keys()], { languages, locales, until });
      if (answer.kind !== "answered") return answer;
      const known = brought.size;
      for (const [entry, part] of answer.parts) {
        for (const { target, type, follows } of part.lacks) {
          if (!follows || leftOut.has(target)) continue;
          const at = brought.get(target);
          if (at === undefined) brought.set(target, { target, type, by: [entry] });
          else if (!at.by.includes(entry)) at.by.push(entry);
        }
      }
      if (brought.size === known) return { ...answer, brought: [...brought.values()] };
    }
  }

  /** A language's own dry run: ready unless the core refuses it for its content or rights. Approval is the publish flow's to ask. */
  #checkLanguage(entry: string, locale: string, withEntries: readonly string[]): Promise<LanguageCheck> {
    const key = `${entry}|${withEntries.join(",")}|${locale}`;
    const known = this.#languageChecks.get(key);
    if (known !== undefined) return known;
    const check = (async (): Promise<LanguageCheck> => {
      try {
        const { result } = await captureDryRun((options) =>
          this.#api.call("entries.publish", { entry, locales: [locale], ...(withEntries.length > 0 ? { with: [...withEntries] } : {}) }, options),
        );
        return { ready: true, pending: result.published !== null || result.unchanged !== true, error: null };
      } catch (error) {
        if (mayPass(error) || !isAroniaError(error)) throw error;
        // A scheduled changeset in the way is no fault of the language: the dry run of what is chosen says so.
        if (error.reason === "approvalRequired" || error.reason === "approvalStale" || error.reason === "breaksScheduled") return { ready: true, pending: true, error: null };
        const about = error.fieldErrors.filter((e) => e.entry === undefined || e.entry === entry);
        const others = error.fieldErrors.filter((e) => e.entry !== undefined && e.entry !== entry);
        // Another entry's problem goes to its own row; a language refused only for what it needs still goes in the dry run.
        if (about.length === 0 && others.length > 0) return { ready: true, pending: true, error: null };
        if (about.length > 0 ? about.every(isNeed) : error.reason === "requiredRefNotLive" || error.reason === "parentNotLive") return { ready: true, pending: true, error: null };
        return { ready: false, pending: true, error };
      }
    })();
    this.#languageChecks.set(key, check);
    return check;
  }

  async #askAbout(entries: readonly string[], choice: { languages?: readonly string[] | undefined; locales?: readonly string[] | undefined; until?: string | null | undefined }): Promise<Answer> {
    try {
      // Before the dry run: an edit saved between them makes the revision too old, never too new.
      const drafts = new Map(await fewAtATime(entries, async (e) => [e, await this.#drafts(e)] as const));
      const revisions = new Map([...drafts].map(([e, items]) => [e, revisionOf(items)]));
      const until = choice.until ?? null;
      let input: PublishInput = inputOf(entries, until);
      let languages: Map<string, LanguageCheck> | undefined;
      if (choice.languages !== undefined && choice.languages.length > 1) {
        const first = entries[0]!;
        const withEntries = entries.slice(1);
        const checked = await fewAtATime(choice.languages, async (locale) => [locale, await this.#checkLanguage(first, locale, withEntries)] as const);
        languages = new Map(checked);
        const ready = choice.languages.filter((locale) => languages!.get(locale)?.ready === true && languages!.get(locale)?.pending === true);
        const chosen = choice.locales === undefined ? ready : choice.locales.filter((locale) => languages!.get(locale)?.ready === true && languages!.get(locale)?.pending === true);
        if (chosen.length === 0) {
          // Nothing to send as locales: never send an empty list. Keep the entry as something to take along
          // (when any language has changes) so asking for approval or scheduling can still move it whole.
          const anyPending = [...languages.values()].some((check) => check.pending);
          const parts = new Map<string, Part>(
            entries.map((entry, i) => [
              entry,
              {
                publishes: null,
                nothing: i === 0 ? !anyPending : false,
                approval: false,
                problems: [],
                refusal: null,
                needs: [],
                lacks: [],
                away: [],
                gone: false,
              },
            ]),
          );
          return { kind: "answered", input, parts, brought: [], withoutText: [], token: null, refused: null, revisions, languages };
        }
        input = { ...input, locales: [...chosen] };
      }
      const kept = languages === undefined ? {} : { languages };
      const probeKey = `${(input.locales ?? []).join(",")}|${until ?? ""}`;
      const known = this.#probe?.entries === entries.join() && this.#probe.locales === probeKey ? this.#probe.tried : null;
      this.#probe = null;
      const { result, token, error } = known ?? (await this.#try(input));
      const refs = notLiveIn(result === null ? error.extensions?.["warnings"] : result.warnings).items.filter((r) => entries.includes(r.entry));
      const bare = withoutTextIn(result === null ? error.extensions?.["warnings"] : result.warnings).items.filter((r) => entries.includes(r.entry));
      const edited = await this.#editedPictures(entries, refs);
      if (result !== null) {
        const { lacks } = await this.#missing(entries, [], refs, edited, input);
        const parts = new Map([...partsOf(input, result)].map(([entry, part]) => [entry, { ...part, lacks: lacks.get(entry) ?? [] }]));
        return { kind: "answered", input, parts, brought: [], withoutText: bare, token, refused: null, revisions, ...kept };
      }
      // Its end time, or another entry's, is in the way: nothing is wrong with the writing. That somebody has to approve it is known all the same.
      if (refusesEnd(error, until !== null)) {
        const asks = entries.filter((entry) => error.fieldErrors.some((e) => e.code === "approvalRequired" && (e.entry ?? entry) === entry));
        const parts = new Map(asks.map((entry): [string, Part] => [entry, { publishes: null, nothing: false, approval: true, problems: [], refusal: null, needs: [], lacks: [], away: [], gone: false }]));
        return { kind: "answered", input, parts, brought: [], withoutText: bare, token: null, refused: error, revisions, ...kept };
      }
      // A scheduled changeset is in the way, and what is wrong in it is no fault of these.
      if (error.reason === "breaksScheduled") return { kind: "answered", input, parts: new Map(), brought: [], withoutText: bare, token: null, refused: error, revisions, ...kept };
      const only = entries.length === 1 ? { entry: entries[0]! } : {};
      const errors = error.fieldErrors.map((e) => ({ ...only, ...e })).filter((e) => e.entry !== undefined);
      const whole = errors.length === 0;
      if (whole && !isRight({ pointer: "", code: error.reason ?? "", message: "" })) return { kind: "answered", input, parts: new Map(), brought: [], withoutText: bare, token: null, refused: error, revisions, ...kept };
      // Refused for the right to publish, before the core looked at the writing: that is asked about by itself, or it would only
      // stop the request once the entries have moved into its changeset.
      const isRefused = (entry: string) => (whole || errors.some((e) => e.entry === entry && isRight(e))) && !errors.some((e) => e.entry === entry && !isRight(e));
      const asked = entries.filter(isRefused);
      const looked = await fewAtATime(asked, (e) => this.#validate(e));
      // A picture that goes along is judged as the site has it then, which one entry's own validation can't say.
      const described = asked.length > 0 && entries.length > 1 ? await this.#withoutText(entries) : looked.flatMap((l) => l.withoutText);
      // What is ticked goes along.
      const found = looked.flatMap((l) => l.errors).filter((e) => !isNeed(e) || !entries.includes(e.target!));
      const unseen = looked.flatMap((l) => l.notLive).filter((r) => !entries.includes(r.target) && !refs.some((known) => known.entry === r.entry && known.target === r.target));
      const { needs, lacks } = await this.#missing(entries, [...errors, ...found].filter(isNeed), [...refs, ...unseen], edited, input);
      const parts = new Map(
        await fewAtATime(entries, async (entry): Promise<[string, Part]> => {
          const own: ProblemError[] = [...(whole ? [{ pointer: "/entry", code: error.reason!, message: error.detail ?? error.title, entry }] : errors), ...found].filter((e) => e.entry === entry);
          if (own.some((e) => e.code === "entry")) return [entry, { publishes: null, nothing: false, approval: false, problems: [], refusal: null, needs: [], lacks: [], away: [], gone: true }];
          const denied = own.some((e) => e.code === "missingPermission");
          const mayAsk = denied && (await this.#mayWrite(entry));
          const items = drafts.get(entry);
          const isEmpty = items !== null && items !== undefined && sharedOf(items).length === 0;
          // The core reads a page that was never live and whose draft moved away as empty fields, which doesn't say where it went.
          const away = own.some((e) => e.code === "requiredMissing") && items ? awayIn(items) : [];
          if (away.length > 0) return [entry, { publishes: null, nothing: false, approval: false, problems: [], refusal: null, needs: [], lacks: [], away, gone: false }];
          return [
            entry,
            {
              publishes: null,
              nothing: own.length === 0 && isEmpty,
              approval: own.some((e) => e.code === "approvalRequired") || mayAsk,
              problems: own.filter((e) => !isNeed(e) && !(e.code === "approvalRequired") && !(e.code === "missingPermission" && mayAsk)),
              refusal: !whole && errors.every((e) => e.entry === entry && !isNeed(e) && !isRight(e)) && !onlyFields(error) ? error : null,
              needs: needs.get(entry) ?? [],
              lacks: lacks.get(entry) ?? [],
              away: [],
              gone: false,
            },
          ];
        }),
      );
      return { kind: "answered", input, parts, brought: [], withoutText: [...bare, ...described.filter((r) => !bare.some((known) => known.entry === r.entry && known.target === r.target))], token: null, refused: null, revisions, ...kept };
    } catch (error) {
      return { kind: "failed", error };
    }
  }

  async #try(input: PublishInput): Promise<Tried> {
    try {
      return { ...(await captureDryRun((options) => this.#api.call("entries.publish", input, options))), error: null };
    } catch (error) {
      if (mayPass(error) || !isAroniaError(error)) throw error;
      return { result: null, token: null, error };
    }
  }

  /** What would stop an entry whoever publishes it, and what it refers to that isn't live (entries.validate). */
  async #validate(entry: string): Promise<{ errors: ProblemError[]; notLive: NotLive[]; withoutText: NotLive[] }> {
    if (!mayRun(this.#access, "entries.validate")) return { errors: [], notLive: [], withoutText: [] };
    try {
      const answer = await this.#api.call("entries.validate", { entry });
      return { errors: problemsFound(answer, entry).map((e) => ({ ...e, entry })), notLive: notLiveIn(answer.warnings).items.filter((r) => r.entry === entry), withoutText: withoutTextIn(answer.warnings).items.filter((r) => r.entry === entry) };
    } catch (error) {
      if (mayPass(error)) throw error;
      return { errors: [], notLive: [], withoutText: [] };
    }
  }

  /** The pictures without a description where all of these go live together (entries.validate, `with` the others). */
  async #withoutText(entries: readonly string[]): Promise<NotLive[]> {
    if (!mayRun(this.#access, "entries.validate")) return [];
    try {
      const { entry, with: others } = inputOf(entries, null);
      return withoutTextIn((await this.#api.call("entries.validate", { entry, with: others })).warnings).items.filter((r) => entries.includes(r.entry));
    } catch (error) {
      if (mayPass(error)) throw error;
      return [];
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

  /** What an entry is, or null when it can't be read. */
  #head(entry: string): Promise<Head | null> {
    const known = this.#heads.get(entry);
    if (known !== undefined) return known;
    const read = (async () => {
      try {
        const { type, sys } = await this.#api.call("entries.get", { entry });
        return { type, mayWrite: mayChangeSomewhere(this.#access, sys.site, type) && writes(rightsFor(this.#access, sys.site, type, sys.rights)) };
      } catch (error) {
        if (mayPass(error)) throw error;
        return null;
      }
    })();
    this.#heads.set(entry, read);
    return read;
  }

  /** Whether the person may write an entry they may not publish. */
  async #mayWrite(entry: string): Promise<boolean> {
    return (await this.#head(entry))?.mayWrite === true;
  }

  async #titleIn(entry: string, changeset: string): Promise<string | null> {
    try {
      return (await this.#api.call("entries.get", { entry, changeset })).sys.title;
    } catch (error) {
      if (mayPass(error)) throw error;
      return null;
    }
  }

  /** The published pictures used by the open form's entry that have edits waiting, which goes for a description changed in it. */
  async #editedPictures(entries: readonly string[], refs: readonly NotLive[]): Promise<NotLive[]> {
    const { entry, pictures } = this.#used;
    if (!entries.includes(entry)) return [];
    const left = pictures.filter((p) => !entries.includes(p) && !refs.some((r) => r.target === p));
    const edited = await fewAtATime(left, async (p) => sharedOf((await this.#drafts(p)) ?? []).some((d) => d.changedFields.length > 0));
    return left.filter((_, i) => edited[i]).map((target) => ({ entry, target, pointer: "", locales: [] }));
  }

  /**
   * What each entry needs, and what it refers to that won't be on the site, with the way to each: a dry run with all of them says
   * whether ticking it would do.
   */
  async #missing(entries: readonly string[], errors: readonly ProblemError[], notLive: readonly NotLive[], edited: readonly NotLive[], input: PublishInput): Promise<{ needs: Map<string, Need[]>; lacks: Map<string, Lack[]> }> {
    const refs = [...notLive, ...edited];
    const needs = new Map<string, Need[]>();
    const lacks = new Map<string, Lack[]>();
    const missing = [...new Set([...errors.map((e) => e.target!), ...refs.map((r) => r.target)])];
    if (missing.length === 0) return { needs, lacks };
    const extra = missing.filter((target) => !entries.includes(target));
    // Before the dry run, as the entries' own.
    const drafts = new Map(await fewAtATime(missing, async (e) => [e, await this.#drafts(e)] as const));
    let probed: readonly ProblemError[] = [];
    let absent = notLive;
    if (extra.length > 0) {
      const tried = await this.#try({
        ...inputOf([...entries, ...extra], input.publishUntil ?? null),
        ...(input.locales === undefined ? {} : { locales: [...input.locales] }),
      });
      this.#probe = { entries: [...entries, ...extra].join(), locales: `${(input.locales ?? []).join(",")}|${input.publishUntil ?? ""}`, tried };
      probed = tried.error?.fieldErrors ?? [];
      absent = notLiveIn(tried.result === null ? tried.error.extensions?.["warnings"] : tried.result.warnings).items;
    }
    const wayTo = async (entry: string, target: string, locales: readonly string[]): Promise<Way> => {
      const items = drafts.get(target) ?? null;
      const wouldnt = probed.some((e) => e.entry === entry && e.target === target) || absent.some((r) => r.entry === entry && r.target === target);
      if (extra.includes(target) && (items === null || sharedOf(items).length > 0) && !wouldnt) {
        const own = probed.filter((e) => e.entry === target && !isNeed(e) && e.code !== "approvalRequired");
        const stop = own.find((e) => e.code !== "missingPermission") ?? (own.length > 0 && !(await this.#mayWrite(target)) ? own[0] : undefined);
        if (stop === undefined) return { kind: "tick" };
        // Empty fields, because its edits moved into a changeset.
        if (stop.code !== "requiredMissing" || items === null || awayIn(items).length === 0) return { kind: "stopped", error: stop };
      }
      const held = items?.find((d) => d.changeset !== null && (d.locale === null || locales.length === 0 || locales.includes(d.locale)));
      return held?.changeset ? { kind: "changeset", id: held.changeset.id, title: held.changeset.title, entryTitle: await this.#titleIn(target, held.changeset.id) } : { kind: "nothing" };
    };
    const asking = probed.some((e) => isRight(e) && entries.includes(e.entry ?? ""));
    const me = this.#access?.actor.id ?? null;
    for (const entry of entries) {
      const own = errors.filter((e) => e.entry === entry);
      for (const target of new Set(own.map((e) => e.target!))) {
        const locales = [...new Set(own.flatMap((e) => (e.target === target && e.locale ? [e.locale] : [])))];
        needs.set(entry, [...(needs.get(entry) ?? []), { target, locales, way: await wayTo(entry, target, locales) }]);
      }
      for (const ref of refs.filter((r) => r.entry === entry)) {
        const way = await wayTo(entry, ref.target, ref.locales);
        const type = (await this.#head(ref.target))?.type ?? null;
        const shared = sharedOf(drafts.get(ref.target) ?? []);
        // Until it is known who the person is, nobody is someone else, and nothing is ticked for them.
        const by = me === null ? null : (shared.map((d) => d.updatedBy).find((actor) => actor.id !== me) ?? null);
        const asks = !asking && probed.some((e) => e.entry === ref.target && isRight(e));
        const follows = way.kind === "tick" && shared.length > 0 && me !== null && by === null && !asks && type !== null && this.#isMedia(type);
        const live = edited.includes(ref);
        // Its page works without it, so one that doesn't go along isn't spoken of here: the lists have it.
        if (live && !follows) continue;
        lacks.set(entry, [...(lacks.get(entry) ?? []), { ...ref, type, way, by, live, asks, follows }]);
      }
    }
    return { needs, lacks };
  }
}

/** Every problem a validation found, one error for each: a problem that names no field is one about its entry. */
export function problemsFound({ valid, problem, problems }: Pick<AuthoringResult<"entries.validate">, "valid" | "problem" | "problems">, entry: string | null): ProblemError[] {
  if (valid) return [];
  const all = problems && problems.length > 0 ? problems : problem ? [{ entry, problem }] : [];
  return all.flatMap(({ entry: about, problem: p }): ProblemError[] => {
    const at = about ?? entry;
    const named = at === null ? {} : { entry: at };
    const errors = (p.errors ?? []) as ProblemError[];
    return errors.length > 0 ? errors.map((e) => ({ ...named, ...e })) : [{ ...named, pointer: "/entry", code: p.reason ?? "problem", message: p.detail ?? p.title }];
  });
}

const inputOf = (entries: readonly string[], until: string | null): PublishInput => ({ entry: entries[0]!, with: entries.slice(1), ...(until === null ? {} : { publishUntil: until }) });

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
  const part = (changes: PublishResult["changes"], published: PublishResult["published"] | undefined, until: Until | null = null): Part => ({ publishes: published ? { changes, published, until } : null, nothing: !published, approval: false, problems: [], refusal: null, needs: [], lacks: [], away: [], gone: false });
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
  /** Asks about what is ticked: one question at a time, and the newest set once an answer is here. */
  ask: (question: Question) => void;
  /** The same, with everything read anew: something it was judged by was written. */
  askAnew: (question: Question) => void;
  /** Reads everything anew, and answers with what the entries are now. */
  again: (question: Question) => Promise<Answer>;
  unsaved: () => void;
  clear: () => void;
}

/** `before`: writes what the open form holds, and whether all of it is saved. */
export function useChecks(api: AuthoringClient, access: Access | undefined, before: () => Promise<boolean>, isMedia: (type: string) => boolean, used: Used): Checks {
  const [state, setState] = useState<{ answer: Answer | null; checking: boolean }>({ answer: null, checking: false });
  const live = useRef({ api, access, before, isMedia, used });
  live.current = { api, access, before, isMedia, used };
  const asker = useRef<Asker | null>(null);
  /** What was asked about last, and how many times anything was. */
  const wanted = useRef<{ question: Question; run: number }>({ question: NOTHING, run: 0 });
  const running = useRef(false);

  const pump = useCallback(async () => {
    for (;;) {
      const { question, run } = wanted.current;
      let answer: Answer | null = null;
      if (question.entries.length > 0) {
        try {
          answer = (await live.current.before()) ? await (asker.current ??= new Asker(live.current.api, live.current.access, live.current.isMedia, live.current.used)).ask(question) : { kind: "unsaved" };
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
    (question: Question) => {
      wanted.current = { question, run: wanted.current.run + 1 };
      setState((now) => ({ ...now, checking: question.entries.length > 0 }));
      if (running.current) return;
      running.current = true;
      void pump();
    },
    [pump],
  );
  const askAnew = useCallback(
    (question: Question) => {
      asker.current = null;
      ask(question);
    },
    [ask],
  );
  // Who the person is came after the first answer: asked again, since what goes along depends on it.
  const me = access?.actor.id ?? null;
  useEffect(() => {
    const { question } = wanted.current;
    if (me === null || question.entries.length === 0) return;
    asker.current = null;
    ask(question);
  }, [me, ask]);
  const again = useCallback(async (question: Question) => {
    const run = (wanted.current = { question, run: wanted.current.run + 1 }).run;
    asker.current = new Asker(live.current.api, live.current.access, live.current.isMedia, live.current.used);
    const answer = await asker.current.ask(question);
    if (wanted.current.run === run) setState({ answer, checking: false });
    return answer;
  }, []);
  const unsaved = useCallback(() => setState({ answer: { kind: "unsaved" }, checking: false }), []);
  const clear = useCallback(() => {
    wanted.current = { question: NOTHING, run: wanted.current.run + 1 };
    asker.current = null;
    setState({ answer: null, checking: false });
  }, []);
  useEffect(() => clear, [clear]);
  return { ...state, ask, askAnew, again, unsaved, clear };
}
