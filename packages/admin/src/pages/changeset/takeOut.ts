// One entry out of a scheduled changeset (docs/spec/13-admin.md#changesets): the changeset comes off its schedule
// (changesets.unschedule), the entry's changes go out of it into the shared draft, or away (changesets.removeEntry), and it is scheduled again for the same time
// (changesets.schedule). `check` says beforehand what can be known. What comes next, and what the person is told, is read from the
// changeset before the first step and after each one, answered, refused or lost: never from which call was sent last. A changeset
// that isn't as the last step left it was changed by someone else, and nothing more is done to it. Every write carries an
// idempotency key, the same one when the same call is tried again. It holds no rule: each step is the core's to refuse.
import type { AuthoringCallOptions, AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { isAroniaError } from "@aronia-cms/client";
import { captureDryRun, confirmed, dryRunOutdated } from "../../confirmation.js";
import { notAsItIs, sameReaders, widerReaders, type EditsGo, type NotAsItIs, type WiderReaders } from "./EditsGo.js";
import { readMarkers } from "../../editor/session.js";
import { CallKeys, fewAtATime, lapseOf, mayPass, type Lapse } from "../../editor/publish/sharedMove.js";

export type View = AuthoringResult<"changesets.get">;
export type Held = View["entries"][number];

export type TakeOutStep = "unschedule" | "remove" | "schedule";

/** Less than this before it is due, the three steps may not be through in time. */
export const MARGIN_MS = 2 * 60_000;

/** An entry named in the dialog. */
export interface Named {
  id: string;
  title: string | null;
  type: string;
  /** On a site the person doesn't read. */
  unreadable?: boolean;
}

/** What of a changeset's entry names it. */
export const named = ({ id, title, type, unreadable }: Named): Named => ({ id, title, type, ...(unreadable ? { unreadable } : {}) });

/** Why it can't start, as far as that can be known. */
export type Blocked =
  | { why: "state"; view: View }
  | { why: "gone"; view: View }
  | { why: "only"; view: View }
  | { why: "due"; view: View }
  | { why: "children"; view: View; entries: Named[] }
  | { why: "refused"; view: View; error: unknown };

export interface CanGo {
  kind: "ready";
  view: View;
  at: string;
  entry: Held;
  usedBy: Named[];
  /** The entries only the changeset has that this one refers to or is under: its edits can't be kept without them. */
  needs: Named[];
  /** What won't be in the shared draft as it is, as far as it can be read. The step's own dry run decides. */
  notAsItIs: NotAsItIs;
  /** The fields both sides changed where one of them has a choice waiting already: the edits can't be kept before it is made. */
  undecided: string[];
}

export type Checked = CanGo | ({ kind: "blocked" } & Blocked);

/** What there is to say about where it stopped, besides what the changeset is. */
export type Why =
  /** Nothing: it was read again after it couldn't be, and can go on. */
  | { why: "paused" }
  | { why: "error"; error: unknown }
  /** The changeset isn't what was checked, or what the last step made it. */
  | { why: "changed" }
  /** Someone is editing the entry's draft in the changeset. */
  | { why: "leased"; messages: string[] }
  /** With its edits kept, more people may read the entry than before. `despiteLease`: the person went on past someone's editing before this. */
  | { why: "widens"; readers: WiderReaders; despiteLease: boolean }
  | { why: "lapse"; lapse: Lapse };

export type Outcome =
  | { kind: "done"; view: View; notAsItIs: NotAsItIs }
  /** The changeset couldn't be read, so nothing is known of it. `sent`: a step was, which may have changed it. */
  | { kind: "unknown"; error: unknown; sent: boolean }
  /** `view`: the changeset as it is now. */
  | ({ kind: "stopped"; view: View } & Why);

const WRITABLE: readonly string[] = ["open", "in_review", "approved"];

/** Whether a changeset can be written to: it isn't on the schedule, published or abandoned. */
export const isOffSchedule = (view: View): boolean => WRITABLE.includes(view.state);

export const holds = (view: View, entry: string): boolean => view.entries.some((e) => e.id === entry);

/** What an entry is in the changeset: the parts at their revisions, and its structural changes. */
export const printOf = (e: Held): string => JSON.stringify([e.id, e.parts.map((p) => `${p.locale ?? "-"}@${p.revision}`).sort(), e.changes.map((c) => `${c.kind}:${c.locale ?? "-"}`).sort()]);

const restOf = (view: View, entry: string): string =>
  view.entries
    .filter((e) => e.id !== entry)
    .map(printOf)
    .sort()
    .join("|");

const NOTHING: NotAsItIs = { leftOut: [], fields: [] };

/** The entries whose drafts in the changeset refer to one, or with `out` those it refers to. */
export async function referring(api: AuthoringClient, changeset: string, entry: string, direction: "in" | "out" = "in"): Promise<Set<string>> {
  const found = new Set<string>();
  let cursor: string | null = null;
  do {
    const page: AuthoringResult<"entries.whereUsed"> = await api.call("entries.whereUsed", { entry, changeset, limit: 200, ...(direction === "out" ? { direction } : {}), ...(cursor !== null ? { cursor } : {}) });
    for (const item of page.items) found.add(direction === "out" ? item.to.id : item.from.id);
    cursor = page.next ?? null;
  } while (cursor !== null);
  return found;
}

/** The parent, in the changeset, of each page it creates or moves. */
export async function parentsIn(api: AuthoringClient, changeset: string, entries: readonly Held[]): Promise<Map<string, string | null>> {
  const placed = entries.filter((e) => !e.unreadable && (e.created || e.changes.some((c) => c.kind === "move")));
  const parents = await fewAtATime(placed, async (e) => (await api.call("entries.get", { entry: e.id, changeset })).sys.parent ?? null);
  return new Map(placed.map((e, i) => [e.id, parents[i]!]));
}

/** A published entry's structural changes, and the fields that the shared draft changes too. */
export async function notKept(api: AuthoringClient, entry: Held): Promise<NotAsItIs & { undecided: string[] }> {
  // Only what is published has an end time, so no draft holds one.
  const ends = entry.changes.some((c) => c.kind === "publishUntil") ? ["publishUntil"] : [];
  if (entry.created) return { ...NOTHING, leftOut: ends, undecided: [] };
  const { items } = await api.call("drafts.list", { entry: entry.id });
  const fields: string[] = [];
  const undecided: string[] = [];
  for (const part of entry.parts) {
    const shared = items.find((d) => d.changeset === null && d.locale === part.locale);
    const both = part.changedFields.filter((f) => shared?.changedFields.includes(f));
    fields.push(...both);
    if (shared === undefined || both.length === 0) continue;
    const waiting = new Set(readMarkers(part.conflicts).map((m) => m.field));
    if (shared.conflicts > 0) {
      const read = await api.call("entries.get", { entry: entry.id, ...(part.locale !== null ? { locale: part.locale } : {}) });
      for (const { field } of readMarkers(read.sys.conflicts)) waiting.add(field);
    }
    undecided.push(...both.filter((f) => waiting.has(f)));
  }
  const kinds = [...new Set(entry.changes.map((c) => c.kind))].filter((kind) => kind !== "create" && kind !== "publishUntil");
  const live = kinds.length > 0 && (await api.call("entries.get", { entry: entry.id })).sys.status !== "unpublished";
  return { leftOut: [...(live ? kinds : []), ...ends], fields: [...new Set(fields)], undecided: [...new Set(undecided)] };
}

export class TakeOut {
  readonly #api: AuthoringClient;
  readonly #changeset: string;
  readonly #entry: string;
  readonly #keys = new CallKeys();
  #at = "";
  /** The changeset's version as the person was shown it, then as the last step of this dialog's left it. */
  #version = 0;
  /** It was approved before the entry goes out, which drops the approval: one version more, after the answer. */
  #approved = false;
  /** Taking it off its schedule was sent, and it isn't known whether that is what did it. */
  #unsure = false;
  #sent = false;
  #removing = true;
  #edits: EditsGo = "keep";
  /** What the core said of the move. */
  #notAsItIs: NotAsItIs = NOTHING;
  /** What the last step failed with, for when the changeset can be read again. */
  #error: unknown = null;
  #print = "";
  #rest = "";

  constructor(api: AuthoringClient, changeset: string, entry: string) {
    this.#api = api;
    this.#changeset = changeset;
    this.#entry = entry;
  }

  /** Reads the changeset as it is, and what would stop a step. Changes nothing. */
  async check(): Promise<Checked> {
    const view = await this.#read();
    const entry = view.entries.find((e) => e.id === this.#entry);
    if (view.state !== "scheduled" || view.publishAt === null) return { kind: "blocked", why: "state", view };
    if (entry === undefined) return { kind: "blocked", why: "gone", view };
    if (view.entries.length === 1) return { kind: "blocked", why: "only", view };
    if (Date.parse(view.publishAt) - Date.now() < MARGIN_MS) return { kind: "blocked", why: "due", view };
    try {
      await this.#api.call("changesets.unschedule", { changeset: this.#changeset, version: view.version }, { dryRun: true });
    } catch (error) {
      if (isAroniaError(error)) return { kind: "blocked", why: "refused", view, error };
      throw error;
    }
    const usedBy = await this.#usedBy(view);
    if (entry.created) {
      // Kept or not, it wouldn't be live, and the rest couldn't be scheduled.
      const children = await this.#children(view);
      if (children.length > 0) return { kind: "blocked", why: "children", view, entries: children };
    }
    const [needs, { undecided, ...notAsItIs }] = await Promise.all([this.#needs(view), notKept(this.#api, entry)]);
    this.#at = view.publishAt;
    this.#version = view.version;
    this.#print = printOf(entry);
    this.#rest = restOf(view, this.#entry);
    return { kind: "ready", view, at: view.publishAt, entry, usedBy, needs, notAsItIs, undecided };
  }

  /** The three steps, from where the changeset is. `shownReaders`: who the person was told may read the entry, and went on: anyone else is asked about again. `removing` false: only schedules it again, with the entry still in it. */
  async run({ removing = true, edits = "keep", despiteLease = false, despiteLapse = false, shownReaders = null, onStep }: { removing?: boolean; edits?: EditsGo; despiteLease?: boolean; despiteLapse?: boolean; shownReaders?: WiderReaders | null; onStep?: (step: TakeOutStep) => void } = {}): Promise<Outcome> {
    this.#removing = removing;
    this.#edits = edits;
    this.#error = null;
    let last: TakeOutStep | null = null;
    for (;;) {
      const now = await this.#look();
      if (now.kind !== "stopped" || now.why !== "paused") return now;
      const { view } = now;
      const step = view.state === "scheduled" ? "unschedule" : removing && holds(view, this.#entry) ? "remove" : "schedule";
      // It was answered, and is still to be done: someone took it back.
      if (step === last) return { kind: "stopped", view, why: "changed" };
      last = step;
      onStep?.(step);
      try {
        const why = await this.#step(step, view, despiteLease, despiteLapse, shownReaders);
        if (why !== null) return { kind: "stopped", view, ...why };
      } catch (error) {
        this.#error = error;
        const after = await this.#look();
        return after.kind === "stopped" && after.why === "paused" ? { ...after, why: "error", error } : after;
      }
    }
  }

  /** Reads the changeset again after it couldn't be, and says where it is. Goes on with nothing. */
  async look(): Promise<Outcome> {
    const now = await this.#look();
    // A refusal still says why it stopped. A lost answer says nothing any more.
    return now.kind === "stopped" && now.why === "paused" && this.#error !== null && !mayPass(this.#error) ? { ...now, why: "error", error: this.#error } : now;
  }

  /** Where the changeset is: as it should be in the end, changed by someone else, or ready for the next step (`paused`). */
  async #look(): Promise<Outcome> {
    let view: View;
    try {
      view = await this.#read();
    } catch (error) {
      return { kind: "unknown", error, sent: this.#sent };
    }
    if (this.#reached(view)) return { kind: "done", view, notAsItIs: this.#notAsItIs };
    try {
      return { kind: "stopped", view, why: (await this.#own(view)) ? "paused" : "changed" };
    } catch (error) {
      return { kind: "stopped", view, why: "error", error };
    }
  }

  /** Whether the changeset is as it was shown, or as this dialog's own steps left it. */
  async #own(view: View): Promise<boolean> {
    if (!this.#asChecked(view) || (!this.#removing && !holds(view, this.#entry))) return false;
    if (view.version === this.#version) {
      this.#approved = view.state === "approved" && holds(view, this.#entry);
      return true;
    }
    if (view.version !== this.#version + 1 || !isOffSchedule(view)) return false;
    // Off its schedule, by this dialog or by someone else: the same call again is answered as it was the first time, or
    // refused, and changes nothing either way, since it names the version from before.
    if (this.#unsure) {
      try {
        await this.#unschedule();
      } catch (error) {
        if (mayPass(error)) throw error;
        this.#unsure = false;
        return false;
      }
      this.#approved = view.state === "approved";
      return view.version === this.#version;
    }
    if (!this.#approved || view.state !== "in_review" || holds(view, this.#entry)) return false;
    this.#version = view.version;
    this.#approved = false;
    return true;
  }

  async #unschedule(): Promise<void> {
    const input = { changeset: this.#changeset, version: this.#version };
    this.#unsure = true;
    const answer = await this.#write("changesets.unschedule", input, null, (options) => this.#api.call("changesets.unschedule", input, options));
    this.#unsure = false;
    this.#version = answer.version;
  }

  /** One step. What needs the person's word first is answered instead, with nothing written. */
  async #step(step: TakeOutStep, view: View, despiteLease: boolean, despiteLapse: boolean, shownReaders: WiderReaders | null): Promise<Why | null> {
    if (step === "unschedule") {
      await this.#unschedule();
      return null;
    }
    if (step === "remove") {
      // The revision is the one the person was shown: what was written since stays where it is.
      const read = view.entries.find((e) => e.id === this.#entry)?.parts.map((p) => p.revision) ?? [];
      const input = { changeset: this.#changeset, entry: this.#entry, ...(this.#edits === "keep" ? { move: true, ...(read.length > 0 ? { baseRevision: Math.max(...read) } : {}) } : {}) };
      const send = (options: AuthoringCallOptions) => this.#api.call("changesets.removeEntry", input, options);
      const { result, token } = await captureDryRun(send);
      const leased = (result.warnings ?? []).filter((w) => w.code === "leasedBy");
      if (leased.length > 0 && !despiteLease) return { why: "leased", messages: leased.map((w) => w.message) };
      const readers = widerReaders(result.warnings);
      if (readers !== null && !sameReaders(readers, shownReaders)) return { why: "widens", readers, despiteLease };
      this.#notAsItIs = notAsItIs(result.warnings);
      await this.#write("changesets.removeEntry", input, token, send);
      return null;
    }
    const input = { changeset: this.#changeset, publishAt: this.#at, version: view.version, contentHash: view.contentHash };
    const send = (options: AuthoringCallOptions) => this.#api.call("changesets.schedule", input, options);
    const { result, token } = await captureDryRun(send);
    const lapse = lapseOf(result.warnings ?? []);
    if (lapse !== null && !despiteLapse) return { why: "lapse", lapse };
    const { changeset } = await this.#write("changesets.schedule", input, token, send);
    this.#version = changeset.version;
    return null;
  }

  /** The changeset as it is now. */
  #read(): Promise<View> {
    return this.#api.call("changesets.get", { changeset: this.#changeset });
  }

  /** Scheduled as it should be in the end. */
  #reached(view: View): boolean {
    return view.state === "scheduled" && view.publishAt !== null && Date.parse(view.publishAt) === Date.parse(this.#at) && this.#asChecked(view) && this.#removing !== holds(view, this.#entry);
  }

  /** The rest of the changeset is what was checked, and so is the entry while it is in it. */
  #asChecked(view: View): boolean {
    const entry = view.entries.find((e) => e.id === this.#entry);
    return restOf(view, this.#entry) === this.#rest && (entry === undefined || printOf(entry) === this.#print);
  }

  /** The changeset's other entries whose drafts in it refer to the entry. */
  async #usedBy(view: View): Promise<Named[]> {
    const found = await referring(this.#api, this.#changeset, this.#entry);
    return view.entries.filter((e) => e.id !== this.#entry && found.has(e.id)).map(named);
  }

  /** What the changeset created that the entry refers to or is under. */
  async #needs(view: View): Promise<Named[]> {
    const created = view.entries.filter((e) => e.id !== this.#entry && e.created);
    if (created.length === 0) return [];
    const parent = (await this.#api.call("entries.get", { entry: this.#entry, changeset: this.#changeset })).sys.parent;
    const needed = await fewAtATime(created, async (e) => e.id === parent || (await referring(this.#api, this.#changeset, e.id)).has(this.#entry));
    return created.filter((_, i) => needed[i]).map(named);
  }

  /** The pages the changeset creates or moves under the entry. */
  async #children(view: View): Promise<Named[]> {
    const parents = await parentsIn(this.#api, this.#changeset, view.entries.filter((e) => e.id !== this.#entry));
    return view.entries.filter((e) => parents.get(e.id) === this.#entry).map(named);
  }

  async #write<R>(operation: string, input: unknown, token: string | null, send: (options: AuthoringCallOptions) => Promise<R>): Promise<R> {
    this.#sent = true;
    try {
      return await send(confirmed(token, { idempotencyKey: this.#keys.of(operation, input) }));
    } catch (error) {
      if (dryRunOutdated(error)) this.#keys.forget(operation, input);
      throw error;
    }
  }
}
