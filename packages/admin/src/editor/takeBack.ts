// Taking back what the person asked approval of (docs/spec/13-admin.md#where-edits-go): entries go from the changeset to the
// shared draft (changesets.removeEntry with move), each after what it needs that only the changeset has, and a changeset left
// empty is abandoned. `look` says what would go, in which order and what the core says of it. `run` looks again first: when
// anything differs from what the person was shown, nothing more moves. What has moved is read from the changeset, never from
// which call was sent. It holds no rule: each step is the core's to refuse.
import type { AuthoringCallOptions, AuthoringClient } from "@aronia-cms/client/authoring";
import { captureDryRun, confirmed, dryRunOutdated } from "../confirmation.js";
import { returnedOf } from "../model/review.js";
import { notAsItIs, sameReaders, widerReaders, type NotAsItIs, type WiderReaders } from "../pages/changeset/EditsGo.js";
import { holds, isOffSchedule, notKept, parentsIn, printOf, referring, type Held, type Named, type View } from "../pages/changeset/takeOut.js";
import { CallKeys, fewAtATime, mayPass } from "./publish/sharedMove.js";

/** An entry that goes, and what there is to say about it. */
export interface Going {
  held: Held;
  /** It needs another that goes before it, so the core can't check it yet. */
  waits: boolean;
  notAsItIs: NotAsItIs;
  readers: WiderReaders | null;
  /** The core's words about who is editing it. */
  leased: readonly string[];
  /** The fields that have two versions to choose between already: it can't go before one is chosen. */
  undecided: readonly string[];
}

export interface Look {
  view: View;
  /** The entries that go, in order, without those that have gone. */
  going: readonly Going[];
  /** The ticked entries, without the one it is about. */
  ticked: ReadonlySet<string>;
  /** What one of them needs, which only the changeset has, and which isn't ticked. */
  missing: readonly Named[];
  /** The entries that stay and use one that goes and is nowhere else. */
  stillUse: readonly Named[];
  /** What the core refuses, of one of them. */
  refused: { entry: Named; error: unknown } | null;
}

/** What isn't as the person was shown it. */
export type Change =
  | { what: "approved" | "returned" | "asked" | "other" }
  | { what: "edited" | "joined" | "left" | "said"; entries: readonly Named[] };

export type Outcome =
  /** `empty`: nothing is in the changeset, and it is still there. */
  | { kind: "done"; empty: boolean }
  | { kind: "changed"; look: Look; changes: readonly Change[] }
  /** The changeset takes no more changes, or the entry isn't in it any more. */
  | { kind: "closed"; view: View }
  /** `look`: as it is now; null where it couldn't be read. */
  | { kind: "stopped"; look: Look | null; error: unknown };

const named = ({ id, title }: Named): Named => ({ id, title });
const NONE: NotAsItIs = { leftOut: [], fields: [] };

/** A state as the person knows it: one that was sent back is open again. */
const stateOf = (view: View): string => (returnedOf(view) ? "returned" : view.state);

const saidOf = (g: Going): string => JSON.stringify([g.notAsItIs.leftOut, g.notAsItIs.fields, g.leased.length > 0, g.undecided]);
const sameSaid = (one: Going, other: Going): boolean => saidOf(one) === saidOf(other) && (one.readers === null ? other.readers === null : sameReaders(one.readers, other.readers));

export function changesBetween(before: Look, now: Look): Change[] {
  const changes: Change[] = [];
  const [was, is] = [stateOf(before.view), stateOf(now.view)];
  if (was !== is) changes.push({ what: is === "approved" || is === "returned" ? is : is === "in_review" ? "asked" : "other" });
  const [old, held] = [new Map(before.view.entries.map((e) => [e.id, e])), new Map(now.view.entries.map((e) => [e.id, e]))];
  const add = (what: "edited" | "joined" | "left" | "said", entries: Named[]) => (entries.length > 0 ? changes.push({ what, entries: entries.map(named) }) : 0);
  add("joined", now.view.entries.filter((e) => !old.has(e.id)));
  add("left", before.view.entries.filter((e) => !held.has(e.id)));
  add("edited", now.view.entries.filter((e) => old.has(e.id) && printOf(old.get(e.id)!) !== printOf(e)));
  const told = new Map(before.going.map((g) => [g.held.id, g]));
  add("said", now.going.filter((g) => told.has(g.held.id) && !sameSaid(told.get(g.held.id)!, g)).map((g) => g.held));
  if (changes.length === 0 && (before.view.contentHash !== now.view.contentHash || before.going.length !== now.going.length)) changes.push({ what: "other" });
  return changes;
}

export class TakeBack {
  readonly #api: AuthoringClient;
  readonly #changeset: string;
  readonly #entry: string;
  readonly #isMedia: (type: string) => boolean;
  readonly #mayAbandon: boolean;
  readonly #neverLive: boolean;
  readonly #keys = new CallKeys();
  /** What has gone to the shared draft, in order. */
  readonly moved: Named[] = [];
  /** What the changeset's entries use and are under, as long as its content is the same. */
  #links: { of: string; uses: Map<string, Promise<Set<string>>>; usedBy: Map<string, Promise<Set<string>>>; parents: Promise<Map<string, string | null>> } | null = null;

  constructor(api: AuthoringClient, changeset: string, entry: string, { isMedia, mayAbandon, neverLive }: { isMedia: (type: string) => boolean; mayAbandon: boolean; /** The entry was never on the site. */ neverLive: boolean }) {
    this.#api = api;
    this.#changeset = changeset;
    this.#entry = entry;
    this.#isMedia = isMedia;
    this.#mayAbandon = mayAbandon;
    this.#neverLive = neverLive;
  }

  /** Whether the entry it is about is in the shared draft. */
  get out(): boolean {
    return this.#hasMoved(this.#entry);
  }

  /** Reads the changeset as it is and what would go. Changes nothing. `ticked` null: what the entry alone uses. */
  async look(ticked: ReadonlySet<string> | null): Promise<Look | { kind: "closed"; view: View }> {
    const view = await this.#read();
    if (!isOffSchedule(view) || (!this.out && !holds(view, this.#entry))) return { kind: "closed", view };
    const held = new Map(view.entries.map((e) => [e.id, e]));
    const chosen = new Set(ticked === null ? await this.#itsOwn(view) : [...ticked].filter((id) => held.has(id)));
    const first = held.get(this.#entry);
    const goes = [...(first ? [first] : []), ...view.entries.filter((e) => e.id !== this.#entry && chosen.has(e.id))];
    const goIds = new Set(goes.map((e) => e.id));
    const needs = new Map(await fewAtATime(goes, async (e) => [e.id, [...(await this.#uses(view, e))].filter((id) => id !== e.id && held.get(id)?.created === true)] as const));
    const missing = [...new Set([...needs.values()].flat())].filter((id) => !goIds.has(id)).map((id) => named(held.get(id)!));
    const ordered = inOrder(goes, needs);
    const users = await fewAtATime(goes.filter((e) => e.created || (e.id === this.#entry && this.#neverLive)), (e) => this.#usedBy(view, e.id));
    const stillUse = view.entries.filter((e) => !goIds.has(e.id) && users.some((u) => u.has(e.id))).map(named);
    let refused: Look["refused"] = null;
    const going = await fewAtATime(ordered, async (e): Promise<Going> => {
      const at = ordered.indexOf(e);
      const wants = needs.get(e.id)!;
      const plain: Going = { held: e, waits: wants.length > 0, notAsItIs: NONE, readers: null, leased: [], undecided: [] };
      if (wants.some((id) => !goIds.has(id))) return plain;
      if (wants.length > 0 && wants.every((id) => ordered.findIndex((o) => o.id === id) < at)) {
        const { undecided, ...said } = await notKept(this.#api, e);
        return { ...plain, notAsItIs: said, undecided };
      }
      try {
        return this.#told(e, (await captureDryRun(this.#sends(e))).result.warnings);
      } catch (error) {
        // No answer says nothing about the entry.
        if (mayPass(error)) throw error;
        refused ??= { entry: named(e), error };
        return plain;
      }
    });
    return { view, going, ticked: chosen, missing, stillUse, refused };
  }

  /** Moves what was shown. `onOut`: the entry it is about has moved. */
  async run(shown: Look, onOut: () => Promise<void>): Promise<Outcome> {
    try {
      await this.#settle(shown, onOut);
      const now = await this.look(shown.ticked);
      if ("kind" in now) return this.#ended(now);
      const changes = changesBetween(this.#sinceThen(shown, now), now);
      if (changes.length > 0) return { kind: "changed", look: now, changes };
      if (now.refused !== null) return { kind: "stopped", look: now, error: now.refused.error };
      let view = now.view;
      for (const g of now.going) {
        const send = this.#sends(g.held);
        const { result, token } = await captureDryRun(send);
        // The answer to a dry run is the changeset without the entry: the rest must be as it was.
        // (One that was approved is shown without its approval.)
        const other = (result.state !== view.state && !(view.state === "approved" && result.state === "in_review")) || !sameRest(view, result, g.held.id);
        const told = this.#told(g.held, result.warnings);
        if (other || !sameSaid(told, g)) return await this.#changed(now, g, told);
        await this.#write("changesets.removeEntry", inputOf(this.#changeset, g.held), token, send);
        this.moved.push(named(g.held));
        if (g.held.id === this.#entry) await onOut();
        // A write drops an approval as the call ends.
        view = { ...view, state: view.state === "approved" ? "in_review" : view.state, entries: view.entries.filter((e) => e.id !== g.held.id) };
      }
      return await this.#abandon();
    } catch (error) {
      return this.#whereItStopped(shown, error, onOut);
    }
  }

  async #whereItStopped(shown: Look, error: unknown, onOut: () => Promise<void>): Promise<Outcome> {
    try {
      await this.#settle(shown, onOut);
      const look = await this.look(shown.ticked);
      if ("kind" in look) return this.#ended(look);
      // Refused because of what someone else did since: that says more than the refusal.
      const changes = mayPass(error) ? [] : changesBetween(this.#sinceThen(shown, look), look);
      return changes.length > 0 ? { kind: "changed", look, changes } : { kind: "stopped", look, error };
    } catch {
      return { kind: "stopped", look: null, error };
    }
  }

  /** After a refusal or a lost answer: what was sent and isn't in the changeset any more is out. */
  async #settle(shown: Look, onOut: () => Promise<void>): Promise<void> {
    const open = shown.going.filter(({ held }) => this.#sent.has(held.id) && !this.#hasMoved(held.id));
    if (open.length === 0) return;
    const view = await this.#read();
    for (const { held } of open) {
      if (holds(view, held.id)) continue;
      this.moved.push(named(held));
      if (held.id === this.#entry) await onOut();
    }
  }

  /** A changeset that takes no more changes. Abandoned with the entry out, it is where this was to bring it. */
  #ended(closed: { kind: "closed"; view: View }): Outcome {
    return closed.view.state === "abandoned" && this.out ? { kind: "done", empty: false } : closed;
  }

  #hasMoved(id: string): boolean {
    return this.moved.some((e) => e.id === id);
  }

  /** What the person was shown, with what this dialog has moved since taken out of it. */
  #sinceThen(shown: Look, now: Look): Look {
    if (!shown.view.entries.some((e) => this.#hasMoved(e.id))) return shown;
    // A write drops an approval, and the content is another without what moved.
    const state = shown.view.state === "approved" && now.view.state === "in_review" ? now.view.state : shown.view.state;
    return { ...shown, view: { ...shown.view, state, contentHash: now.view.contentHash, entries: shown.view.entries.filter((e) => !this.#hasMoved(e.id)) }, going: shown.going.filter((g) => !this.#hasMoved(g.held.id)) };
  }

  /** The moves that were sent for real, answered or not. */
  readonly #sent = new Set<string>();

  /** Something else than was shown came up between two steps. */
  async #changed(shown: Look, g: Going, told: Going): Promise<Outcome> {
    const now = await this.look(shown.ticked);
    if ("kind" in now) return now;
    // Going through the rest again may say it of the entry too: once is enough.
    const changes = changesBetween(this.#sinceThen(shown, now), now).filter((c) => c.what !== "other" && c.what !== "said");
    if (!sameSaid(told, g)) changes.push({ what: "said", entries: [named(g.held)] });
    return { kind: "changed", look: now, changes: changes.length > 0 ? changes : [{ what: "other" }] };
  }

  /** A changeset with nothing in it goes. One that holds anything, added at any moment before, stays. */
  async #abandon(): Promise<Outcome> {
    const view = await this.#read();
    if (view.entries.length > 0) return { kind: "done", empty: false };
    if (!isOffSchedule(view)) return { kind: "done", empty: false };
    if (!this.#mayAbandon) return { kind: "done", empty: true };
    const input = { changeset: this.#changeset, version: view.version };
    const send = (options: AuthoringCallOptions) => this.#api.call("changesets.abandon", input, options);
    const { result, token } = await captureDryRun(send);
    // The dry run's token holds for the content it read, which must be the nothing that was just seen.
    if (result.contentHash !== view.contentHash) return { kind: "done", empty: false };
    await this.#write("changesets.abandon", input, token, send);
    return { kind: "done", empty: false };
  }

  #told(held: Held, warnings: View["warnings"]): Going {
    return { held, waits: false, notAsItIs: notAsItIs(warnings), readers: widerReaders(warnings), leased: (warnings ?? []).filter((w) => w.code === "leasedBy").map((w) => w.message), undecided: [] };
  }

  #sends(held: Held): (options: AuthoringCallOptions) => Promise<View> {
    return (options) => this.#api.call("changesets.removeEntry", inputOf(this.#changeset, held), options);
  }

  #read(): Promise<View> {
    return this.#api.call("changesets.get", { changeset: this.#changeset });
  }

  /** The media and the entries made in the changeset that this one uses, straight or through another, and nothing that stays does. */
  async #itsOwn(view: View): Promise<string[]> {
    const own = new Set<string>();
    const reach = async (from: Held): Promise<void> => {
      const uses = await this.#uses(view, from);
      for (const e of view.entries) {
        if (e.id === this.#entry || own.has(e.id) || !uses.has(e.id) || !(e.created || this.#isMedia(e.type))) continue;
        own.add(e.id);
        await reach(e);
      }
    };
    await reach(view.entries.find((e) => e.id === this.#entry)!);
    for (let again = true; again; ) {
      again = false;
      for (const id of [...own]) {
        const users = await this.#usedBy(view, id);
        if (!view.entries.some((e) => e.id !== id && e.id !== this.#entry && !own.has(e.id) && users.has(e.id))) continue;
        own.delete(id);
        again = true;
      }
    }
    return [...own];
  }

  #linksOf(view: View) {
    if (this.#links?.of !== view.contentHash) this.#links = { of: view.contentHash, uses: new Map(), usedBy: new Map(), parents: parentsIn(this.#api, this.#changeset, view.entries.filter((e) => !this.#isMedia(e.type))) };
    return this.#links;
  }

  /** What an entry refers to in the changeset, and the page it is under. */
  async #uses(view: View, entry: Held): Promise<Set<string>> {
    if (view.entries.length === 1) return new Set();
    const links = this.#linksOf(view);
    const refers = links.uses.get(entry.id) ?? referring(this.#api, this.#changeset, entry.id, "out");
    links.uses.set(entry.id, refers);
    const [found, parents] = await this.#answers(refers, links.parents);
    const parent = parents.get(entry.id);
    return new Set([...found, ...(parent ? [parent] : [])]);
  }

  async #usedBy(view: View, entry: string): Promise<Set<string>> {
    if (view.entries.length === 1) return new Set();
    const links = this.#linksOf(view);
    const refer = links.usedBy.get(entry) ?? referring(this.#api, this.#changeset, entry);
    links.usedBy.set(entry, refer);
    const [found, parents] = await this.#answers(refer, links.parents);
    return new Set([...found, ...[...parents].flatMap(([id, parent]) => (parent === entry ? [id] : []))]);
  }

  /** Both answers. One that failed is asked for again the next time. */
  async #answers(refers: Promise<Set<string>>, parents: Promise<Map<string, string | null>>): Promise<[Set<string>, Map<string, string | null>]> {
    try {
      return await Promise.all([refers, parents]);
    } catch (error) {
      this.#links = null;
      throw error;
    }
  }

  async #write<R>(operation: string, input: { changeset: string; entry?: string }, token: string | null, send: (options: AuthoringCallOptions) => Promise<R>): Promise<R> {
    if (input.entry !== undefined) this.#sent.add(input.entry);
    try {
      return await send(confirmed(token, { idempotencyKey: this.#keys.of(operation, input) }));
    } catch (error) {
      if (dryRunOutdated(error)) this.#keys.forget(operation, input);
      throw error;
    }
  }
}

/** The revision is the one the person was shown. */
function inputOf(changeset: string, held: Held) {
  const read = held.parts.map((p) => p.revision);
  return { changeset, entry: held.id, move: true, ...(read.length > 0 ? { baseRevision: Math.max(...read) } : {}) };
}

/** Whether nothing but one entry differs. */
function sameRest(before: View, after: View, without: string): boolean {
  const rest = (view: View) =>
    view.entries
      .filter((e) => e.id !== without)
      .map(printOf)
      .sort()
      .join("|");
  return rest(before) === rest(after);
}

/** Each entry after those it needs, else as they came. */
function inOrder(entries: readonly Held[], needs: ReadonlyMap<string, readonly string[]>): Held[] {
  const byId = new Map(entries.map((e) => [e.id, e]));
  const seen = new Set<string>();
  const ordered: Held[] = [];
  const add = (e: Held) => {
    if (seen.has(e.id)) return;
    seen.add(e.id);
    for (const id of needs.get(e.id) ?? []) if (byId.has(id)) add(byId.get(id)!);
    ordered.push(e);
  };
  entries.forEach(add);
  return ordered;
}
