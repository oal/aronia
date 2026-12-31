// What publishing everything ticked would do, from one dry run of all of it (entries.publish, `with` the others). The core
// judges the entries together and says of each what it publishes, that it has nothing to, or its problems; nothing here
// decides what may go. Three things are read beside the dry run: each shared draft's revision (drafts.list), which a move
// into a changeset names, so an edit saved since is noticed; whether the person may write an entry they may not publish
// (entries.get), which asking for approval takes, and what would stop the request (entries.validate); and for an entry that needs another which isn't live, whether ticking that
// one would do, which a second dry run with it answers. The same goes for what an entry refers to and won't be live, which the core
// only warns about: a picture the person uploaded goes along unless they leave it out, and anything else is named.
// An entry with several languages has each of them asked about by itself first, so the person can choose among those that are
// ready. What goes out is then named (`locales`), in the dry run and the publish alike.
import { useCallback, useEffect, useRef, useState } from "react";
import { AroniaError, isAroniaError, toProblem, type ProblemError } from "@aronia-cms/client";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, type Access } from "../../app.js";
import { notLiveIn, withoutTextIn, type NotLive } from "../../model/notLive.js";
import { refusesEnd } from "../../model/endTime.js";
import { endTimes, type EndTimed } from "../../model/publishUntil.js";
import { mayChangeSomewhere, rightsFor, writes } from "../../model/rights.js";
import { captureDryRun } from "../../confirmation.js";
import type { Sys } from "../session.js";
import { fewAtATime, mayPass } from "./sharedMove.js";

export type PublishResult = AuthoringResult<"entries.publish">;
export interface PublishInput {
  entry: string;
  with: string[];
  /** The languages of the entry to publish; none (`[]`) for its shared fields alone, left out when all of its pending ones go. */
  locales?: string[];
  /** When `entry` is taken off the site again. */
  publishUntil?: string;
  /** What that time is for, where `locales` are named: none (`[]`) for the whole entry. */
  publishUntilLocales?: string[];
}

/** What a language's own dry run said: ready, whether it has something of its own to publish, or the core's refusal; and what the entry's reads say of it. */
export interface LanguageCheck {
  ready: boolean;
  pending: boolean;
  error: AroniaError | null;
  /** Whether it is on the site now, and whether it ever was; null where it can't be read. */
  live: boolean | null;
  everLive: boolean | null;
  /** Whether two people's changes to it are waiting for a choice. */
  conflicts: boolean;
  /** Who wrote its draft last, and when. */
  edited: { by: Drafts[number]["updatedBy"]; at: string } | null;
  /** The edit leases on its shared draft, the person's own among them. */
  leases: NonNullable<Sys["leases"]>;
}

export interface Moves {
  /** The parts to name; null for all of them. */
  parts: readonly string[] | null;
  /** The languages among them; null where the drafts couldn't be read, and the core brings the others along. */
  locales: readonly string[] | null;
  /** The newest revision of the shared draft in those parts. */
  revision: number | null;
  /** The languages that go though nobody ticked them and that aren't ready, each with what is wrong. */
  unready: ReadonlyMap<string, AroniaError | null>;
}

/** The languages of the first entry, and what of them goes out. */
export interface Languages {
  checks: ReadonlyMap<string, LanguageCheck>;
  /** The ticked ones that can go. */
  chosen: readonly string[];
  /** The fields all languages share have changes, which go along; null where that couldn't be read. */
  shared: boolean | null;
  /** What moves into a changeset, where a matched list's languages go together, whichever are ticked. */
  move: Moves;
  /** The shared draft's revision in each language that has one. */
  revisions: ReadonlyMap<string, number>;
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
      /** The shared drafts' revisions, where they are known: of the parts that go, for an entry whose languages are chosen. */
      revisions: ReadonlyMap<string, number | null>;
      /** The first entry's languages, where they are chosen. */
      languages?: Languages;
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
  // A ticked language that can't go any more, or can now.
  if (JSON.stringify(before.input.locales) !== JSON.stringify(now.input.locales)) return [{ entry: now.input.entry, addresses: null }];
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

/** Whether what moves into a changeset isn't what was shown, in a language nobody ticked too. */
export function movedSince(before: Answer, now: Answer): boolean {
  const shownOf = (answer: Answer) => (answer.kind === "answered" && answer.languages !== undefined ? JSON.stringify([answer.languages.move.parts, answer.languages.move.revision, [...answer.languages.move.unready.keys()]]) : null);
  return shownOf(before) !== shownOf(now);
}

/** Whether all that was written since is in languages that stay as drafts: what goes out is what was shown. */
export function onlyOthersChanged(before: Answer, now: Answer): boolean {
  if (before.kind !== "answered" || now.kind !== "answered" || now.token === null || changedSince(before, now).length > 0) return false;
  const [was, is] = [before.languages, now.languages];
  if (was === undefined || is === undefined) return false;
  return [...new Set([...was.revisions.keys(), ...is.revisions.keys()])].some((locale) => !is.chosen.includes(locale) && was.revisions.get(locale) !== is.revisions.get(locale));
}

type Drafts = AuthoringResult<"drafts.list">["items"];

const isNeed = (e: ProblemError) => (e.code === "requiredRefNotLive" || e.code === "parentNotLive") && e.target !== undefined;
/** Its fields' values are wrong or missing: the errors say it all, each at its field. */
const onlyFields = (error: AroniaError) => error.reason === "requiredMissing" || error.reason === "fieldInvalid";
const isRight = (e: ProblemError) => e.code === "approvalRequired" || e.code === "missingPermission";

interface Validated {
  errors: ProblemError[];
  notLive: NotLive[];
  withoutText: NotLive[];
}
/** What a validation of the first entry asks about: none means every pending part, as the core chooses by default. */
interface ValidationScope {
  locales?: readonly string[];
  invariant?: boolean;
}
/** A language's own dry run, with what only the choice among them needs. */
interface Checked extends LanguageCheck {
  /** It may be written, not published. */
  denied: boolean;
  /** Whether the fields all languages share go along; null where the answer doesn't say. */
  shared: boolean | null;
  /** What it needs that isn't live. The dry run of what is ticked names that, but not for a language that only goes along. */
  needs: AroniaError | null;
}
type Tried = { result: PublishResult; token: string | null; error: null } | { result: null; token: null; error: AroniaError };
interface Head {
  type: string;
  mayWrite: boolean;
  sys: Sys;
}

/** An entry's languages, to choose among. */
export interface LanguageChoice {
  all: readonly string[];
  /** The one the person has open. */
  open: string | null;
  ticked: readonly string[];
  /** They enter a changeset together, whichever are named (a matched list). */
  together: boolean;
}

/** What is asked about: the entries the person ticked, and the media they left out that would go with them. */
export interface Question {
  entries: readonly string[];
  leftOut: ReadonlySet<string>;
  /** The first entry's languages, where it has several. */
  languages?: LanguageChoice;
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
  readonly #languageChecks = new Map<string, Promise<Checked>>();
  readonly #validated = new Map<string, Promise<Validated>>();

  constructor(api: AuthoringClient, access: Access | undefined, isMedia: (type: string) => boolean, used: Used) {
    this.#used = used;
    this.#api = api;
    this.#access = access;
    this.#isMedia = isMedia;
  }

  /** Asks about these entries and the media that goes along with them, which may need more of it. */
  async ask({ entries, leftOut, languages, until = null }: Question): Promise<Answer> {
    const brought = new Map<string, { target: string; type: string | null; by: string[] }>();
    for (;;) {
      const answer = await this.#askAbout([...entries, ...brought.keys()], languages, until);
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
  #checkLanguage(entry: string, locale: string, withEntries: readonly string[], drafts: Drafts | null): Promise<Checked> {
    const key = `${entry}|${withEntries.join(",")}|${locale}`;
    const known = this.#languageChecks.get(key);
    if (known !== undefined) return known;
    const check = (async (): Promise<Checked> => {
      const head = await this.#head(entry, locale);
      const draft = drafts === null ? undefined : sharedOf(drafts).find((d) => d.locale === locale);
      const live = head === null ? null : head.sys.status !== "unpublished";
      const about = {
        live,
        everLive: head === null ? null : live === true || (head.sys.firstPublishedAt ?? null) !== null,
        conflicts: (draft?.conflicts ?? 0) > 0,
        edited: draft === undefined ? null : { by: draft.updatedBy, at: draft.updatedAt },
        leases: (head?.sys.leases ?? []).filter((l) => l.locale === locale && (l.layer ?? null) === null),
        denied: false,
        shared: null,
        needs: null,
      };
      // What has no draft, or one that changes nothing on the site, has nothing of its own to publish.
      if (drafts !== null && (draft === undefined || (draft.changedFields.length === 0 && live !== false))) return { ...about, ready: true, pending: false, error: null };
      const input = { entry, locales: [locale], ...(withEntries.length > 0 ? { with: [...withEntries] } : {}) };
      const ready = { ...about, ready: true, pending: true, error: null };
      const { result, error } = await this.#try(input);
      if (result !== null) {
        const parts = result.published?.parts ?? null;
        return { ...ready, pending: parts === null ? result.unchanged !== true : parts.some((p) => p.locale === locale), shared: parts?.some((p) => p.locale === null) === true };
      }
      // A scheduled changeset in the way is no fault of the language: the dry run of what is chosen says so.
      if (error.reason === "breaksScheduled") return ready;
      const own = error.fieldErrors.filter((e) => e.entry === undefined || e.entry === entry);
      // Another entry's problem goes to its own row.
      if (own.length === 0 && error.fieldErrors.length > 0) return ready;
      const reasons = own.length > 0 ? own : [{ pointer: "/entry", code: error.reason ?? "", message: error.title }];
      // A language refused only for what it needs still goes in the dry run, which names that.
      if (reasons.every(isNeed) || (own.length === 0 && (error.reason === "requiredRefNotLive" || error.reason === "parentNotLive"))) return { ...ready, needs: error };
      const waits = error.reason === "approvalStale" || reasons.every((e) => isRight(e) || isNeed(e));
      const denied = reasons.some((e) => e.code === "missingPermission");
      if (!waits || (denied && head?.mayWrite !== true)) return { ...ready, ready: false, error };
      // Refused before the core looked at the writing, which is asked about by itself, in this language only.
      const found = (await this.#validate(entry, { locales: [locale] })).errors.filter((e) => !isRight(e) && isIn(e, [locale]));
      const refusal = (errors: readonly ProblemError[]) => (errors.length === 0 ? null : new AroniaError(toProblem(422, { title: error.title, code: "validation", reason: errors[0]!.code, detail: errors[0]!.message, errors: errors.map((e) => ({ ...e })) })));
      const problems = refusal(found.filter((e) => !isNeed(e)));
      if (problems !== null) return { ...ready, ready: false, error: problems };
      return { ...ready, denied, error: denied ? error : null, needs: refusal([...own, ...found].filter((e) => isNeed(e) && !withEntries.includes(e.target!))) };
    })();
    this.#languageChecks.set(key, check);
    return check;
  }

  /** What can go out of an entry with several languages, and what does; `locales` null: nothing can. */
  async #chooseLanguages(entry: string, { all, open, ticked, together }: LanguageChoice, withEntries: readonly string[], drafts: Drafts | null): Promise<{ languages: Languages; locales: readonly string[] | null }> {
    const asked = await fewAtATime(all, async (locale) => [locale, await this.#checkLanguage(entry, locale, withEntries, drafts)] as const);
    // Where some languages may be published, those that need somebody's approval for lack of the right are left out. Where none may, all can be asked for.
    const mayPublishSome = asked.some(([, c]) => c.ready && c.pending && !c.denied);
    const checks = new Map(asked.map(([locale, { denied, shared: _, needs: __, ...check }]) => [locale, denied && mayPublishSome ? { ...check, ready: false } : { ...check, error: check.ready ? null : check.error }] as const));
    const pending = [...checks.values()].some((c) => c.pending);
    const isLive = [...checks.values()].some((c) => c.live === true);
    const wasLive = [...checks.values()].some((c) => c.everLive === true);
    const common = drafts === null ? undefined : sharedOf(drafts).find((d) => d.locale === null);
    // Refused, a dry run says nothing of them, and the drafts may not be readable: then it isn't known.
    const known = asked.flatMap(([, c]) => (c.shared === null ? [] : [c.shared]));
    const shared = drafts === null ? (known.length === 0 ? null : known.includes(true)) : common !== undefined && (common.changedFields.length > 0 || !isLive);
    const chosen = all.filter((locale) => ticked.includes(locale) && checks.get(locale)?.ready === true && checks.get(locale)?.pending === true);
    const opened = open !== null && all.includes(open) ? open : null;
    const isUnchanged = opened !== null && checks.get(opened)?.pending === false;
    // The shared fields go with any language, also one without changes; alone, where they are on the site or were.
    const locales = chosen.length > 0 ? chosen : shared && wasLive ? (isUnchanged ? [opened] : []) : !pending && !shared ? [opened ?? all[0]!] : null;
    const invariant = shared === false ? [] : ["invariant"];
    // A matched list's languages with changes enter together, so each is named: the core compares the revision with the named parts alone.
    const hasDraft = (locale: string) => sharedOf(drafts ?? []).some((d) => d.locale === locale && (d.changedFields.length > 0 || (chosen.length === 0 && checks.get(locale)?.live === false)));
    const along = !together ? chosen : drafts === null ? null : all.filter((locale) => chosen.includes(locale) || hasDraft(locale));
    const moved = together && chosen.length === 0 ? null : [...(along ?? chosen), ...invariant];
    const unready = new Map(!together ? [] : asked.flatMap(([locale, c]) => (chosen.includes(locale) || (along !== null && !along.includes(locale)) || (c.ready && c.needs === null) ? [] : [[locale, c.ready ? c.needs : c.error] as const])));
    const move: Moves = { parts: moved, locales: along, revision: revisionOf(drafts, moved), unready };
    const revisions = new Map(sharedOf(drafts ?? []).flatMap((d) => (d.locale === null ? [] : [[d.locale, d.revision] as const])));
    return { languages: { checks, chosen, shared, move, revisions }, locales };
  }

  async #askAbout(entries: readonly string[], choice: LanguageChoice | undefined, until: string | null): Promise<Answer> {
    try {
      // Before the dry run: an edit saved between them makes the revision too old, never too new.
      const drafts = new Map(await fewAtATime(entries, async (e) => [e, await this.#drafts(e)] as const));
      const first = entries[0]!;
      const picked = choice !== undefined && choice.all.length > 1 ? await this.#chooseLanguages(first, choice, entries.slice(1), drafts.get(first) ?? null) : undefined;
      const languages = picked?.languages;
      const revisions = new Map([...drafts].map(([e, items]) => [e, revisionOf(items, e === first && languages !== undefined ? [...languages.chosen, "invariant"] : null)]));
      const input = inputOf(entries, until, picked?.locales ?? undefined);
      if (picked !== undefined && picked.locales === null) {
        // No language to send. The entry is still something to take along: a matched list's goes into a changeset whole.
        const parts = new Map<string, Part>(entries.map((entry) => [entry, { publishes: null, nothing: false, approval: false, problems: [], refusal: null, needs: [], lacks: [], away: [], gone: false }]));
        return { kind: "answered", input, parts, brought: [], withoutText: [], token: null, refused: null, revisions, languages: picked.languages };
      }
      const kept = languages === undefined ? {} : { languages };
      const probeKey = probeOf(input);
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
      // What of the first entry goes: the chosen languages and its invariant part, unless that is known to have no changes. All of a
      // matched list's pending parts do, which is what the core looks at when none are named.
      const scopeOf = (entry: string): ValidationScope =>
        languages === undefined || entry !== first || choice?.together === true ? {} : { locales: languages.chosen, invariant: languages.shared !== false };
      const looked = await fewAtATime(asked, (e) => this.#validate(e, scopeOf(e)));
      // A language that stays a draft stops nothing, nor does one that only goes along: what is wrong in it is said beside its name.
      const isOf = (among: readonly string[] | null | undefined, locales: readonly string[], entry: string | undefined) => !among || entry !== first || locales.length === 0 || locales.some((l) => among.includes(l));
      const goes = (locales: readonly string[], entry: string | undefined) => isOf(languages?.move.locales, locales, entry);
      // A picture that goes along is judged as the site has it then, which one entry's own validation can't say.
      const described = asked.length > 0 && entries.length > 1 ? await this.#withoutText(entries, scopeOf(first)) : looked.flatMap((l) => l.withoutText).filter((r) => goes(r.locales, r.entry));
      // What is ticked goes along.
      const found = looked.flatMap((l) => l.errors).filter((e) => (!isNeed(e) || !entries.includes(e.target!)) && isOf(languages?.chosen, e.locale ? [e.locale] : [], e.entry));
      const unseen = looked.flatMap((l) => l.notLive).filter((r) => goes(r.locales, r.entry) && !entries.includes(r.target) && !refs.some((known) => known.entry === r.entry && known.target === r.target));
      const { needs, lacks } = await this.#missing(entries, [...errors, ...found].filter(isNeed), [...refs, ...unseen], edited, input);
      const parts = new Map(
        await fewAtATime(entries, async (entry): Promise<[string, Part]> => {
          const own: ProblemError[] = [...(whole ? [{ pointer: "/entry", code: error.reason!, message: error.detail ?? error.title, entry }] : errors), ...found].filter((e) => e.entry === entry);
          if (own.some((e) => e.code === "entry")) return [entry, { publishes: null, nothing: false, approval: false, problems: [], refusal: null, needs: [], lacks: [], away: [], gone: true }];
          const denied = own.some((e) => e.code === "missingPermission");
          const mayAsk = denied && (entry === first && languages !== undefined && languages.chosen.length > 0 ? (await Promise.all(languages.chosen.map((l) => this.#head(entry, l)))).every((h) => h?.mayWrite === true) : await this.#mayWrite(entry));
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

  async #try(input: Omit<PublishInput, "with"> & { with?: string[] }): Promise<Tried> {
    try {
      return { ...(await captureDryRun((options) => this.#api.call("entries.publish", input, options))), error: null };
    } catch (error) {
      if (mayPass(error) || !isAroniaError(error)) throw error;
      return { result: null, token: null, error };
    }
  }

  /** What would stop an entry whoever publishes it, and what it refers to that isn't live (entries.validate). */
  #validate(entry: string, scope: ValidationScope = {}): Promise<Validated> {
    const key = `${entry}|${JSON.stringify([scope.locales ?? null, scope.invariant ?? null])}`;
    const known = this.#validated.get(key);
    if (known !== undefined) return known;
    const read = (async (): Promise<Validated> => {
      if (!mayRun(this.#access, "entries.validate")) return { errors: [], notLive: [], withoutText: [] };
      try {
        const answer = await this.#api.call("entries.validate", validationInput(entry, scope));
        return { errors: problemsFound(answer, entry).map((e) => ({ ...e, entry })), notLive: notLiveIn(answer.warnings).items.filter((r) => r.entry === entry), withoutText: withoutTextIn(answer.warnings).items.filter((r) => r.entry === entry) };
      } catch (error) {
        if (mayPass(error)) throw error;
        return { errors: [], notLive: [], withoutText: [] };
      }
    })();
    this.#validated.set(key, read);
    return read;
  }

  /** The pictures without a description where all of these go live together (entries.validate, `with` the others). */
  async #withoutText(entries: readonly string[], scope: ValidationScope = {}): Promise<NotLive[]> {
    if (!mayRun(this.#access, "entries.validate")) return [];
    try {
      const { entry, with: others } = inputOf(entries, null);
      return withoutTextIn((await this.#api.call("entries.validate", { ...validationInput(entry, scope), with: others })).warnings).items.filter((r) => entries.includes(r.entry));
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

  /** What an entry is, in a language where one is named, or null when it can't be read. */
  #head(entry: string, locale: string | null = null): Promise<Head | null> {
    const key = locale === null ? entry : `${entry}|${locale}`;
    const known = this.#heads.get(key);
    if (known !== undefined) return known;
    const read = (async () => {
      try {
        const { type, sys } = await this.#api.call("entries.get", { entry, ...(locale === null ? {} : { locale }) });
        return { type, sys, mayWrite: mayChangeSomewhere(this.#access, sys.site, type) && writes(rightsFor(this.#access, sys.site, type, sys.rights)) };
      } catch (error) {
        if (mayPass(error)) throw error;
        return null;
      }
    })();
    this.#heads.set(key, read);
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
      const tried = await this.#try(inputOf([...entries, ...extra], input.publishUntil ?? null, input.locales));
      this.#probe = { entries: [...entries, ...extra].join(), locales: probeOf(input), tried };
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

/** `until` is the whole entry's time, which has to be said where languages are named: the core takes it as theirs otherwise. */
const inputOf = (entries: readonly string[], until: string | null, locales?: readonly string[]): PublishInput => ({
  entry: entries[0]!,
  with: entries.slice(1),
  ...(locales === undefined ? {} : { locales: [...locales] }),
  ...(until === null ? {} : { publishUntil: until, ...(locales === undefined ? {} : { publishUntilLocales: [] }) }),
});

/** What a dry run asked beside its entries. */
const probeOf = ({ locales, publishUntil }: PublishInput) => JSON.stringify([locales ?? null, publishUntil ?? null]);

/** What an entries.validate call asks about: the first entry's chosen languages and invariant part, or all pending parts. */
const validationInput = (entry: string, scope: ValidationScope): { entry: string; locales?: string[]; invariant?: boolean } => ({
  entry,
  ...(scope.locales === undefined ? {} : { locales: [...scope.locales] }),
  ...(scope.invariant === undefined ? {} : { invariant: scope.invariant }),
});

/** Whether a problem is one of these languages', or of the fields they share. */
const isIn = (e: ProblemError, locales: readonly string[]) => !e.locale || locales.includes(e.locale);

/** The changesets that hold an entry's edits, when the shared draft holds none (what `hasDraftChanges` says of an entry). */
function awayIn(items: Drafts): { id: string; title: string }[] {
  if (sharedOf(items).some((d) => d.changedFields.length > 0)) return [];
  return [...new Map(items.flatMap((d) => (d.changeset ? [[d.changeset.id, { id: d.changeset.id, title: d.changeset.title }] as const] : []))).values()];
}

const sharedOf = (items: Drafts) => items.filter((d) => d.changeset === null);

/** The newest revision of the shared draft, or of the named parts of it. */
function revisionOf(items: Drafts | null, parts: readonly string[] | null = null): number | null {
  const shared = sharedOf(items ?? []).filter((d) => parts === null || parts.includes(d.locale ?? "invariant"));
  return shared.length === 0 ? null : Math.max(...shared.map((d) => d.revision));
}

function partsOf(input: PublishInput, result: PublishResult): Map<string, Part> {
  const part = (changes: PublishResult["changes"], published: PublishResult["published"] | undefined, until: Until | null = null): Part => ({ publishes: published ? { changes, published, until } : null, nothing: !published, approval: false, problems: [], refusal: null, needs: [], lacks: [], away: [], gone: false });
  return new Map([[input.entry, part(result.changes, result.published, result.entry ? { ...result.entry.sys, locale: result.entry.locale } : null)], ...(result.with ?? []).map((w): [string, Part] => [w.entry, part(w.changes, w.published)])]);
}

/** Reads an entry's newest shared-draft revision again (null: not known). */
export async function revisionNow(api: AuthoringClient, entry: string, parts: readonly string[] | null = null): Promise<number | null> {
  return revisionOf((await api.call("drafts.list", { entry })).items, parts);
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
