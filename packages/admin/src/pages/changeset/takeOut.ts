// One entry out of a scheduled changeset (docs/spec/13-admin.md#changesets): the changeset comes off its schedule
// (changesets.unschedule), the entry's changes go out of it (changesets.removeEntry) and it is scheduled again for the same time
// (changesets.schedule). `check` says beforehand what can be known. Every write carries an idempotency key, the same one when the
// same call is tried again. After a step that failed the changeset is read again, so what the person is told is what it is now;
// nothing is removed or scheduled that differs from what was checked. It holds no rule: each step is the core's to refuse.
import type { AuthoringCallOptions, AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { isAroniaError } from "@aronia-cms/client";
import { dryRunOutdated } from "../../api.js";
import { CallKeys, dryRun, fewAtATime, lapseOf, mayPass, type Lapse } from "../../editor/publish/sharedMove.js";

type View = AuthoringResult<"changesets.get">;
type Held = View["entries"][number];

export type TakeOutStep = "unschedule" | "remove" | "schedule";

/** Less than this before it is due, the three steps may not be through in time. */
export const MARGIN_MS = 2 * 60_000;

/** An entry named in the dialog. */
export interface Named {
  id: string;
  title: string | null;
}

/** Why it can't start, as far as that can be known. */
export type Blocked =
  | { why: "state"; view: View }
  | { why: "gone"; view: View }
  | { why: "only"; view: View }
  | { why: "due"; view: View }
  | { why: "referenced" | "children"; view: View; entries: Named[] }
  | { why: "refused"; view: View; error: unknown };

export type Checked = { kind: "ready"; view: View; at: string; entry: Held; usedBy: Named[] } | ({ kind: "blocked" } & Blocked);

export type Outcome =
  | { kind: "done"; view: View }
  /** It stopped. `view`: the changeset as it is now, null when it couldn't be read. */
  | { kind: "stopped"; step: TakeOutStep; view: View | null; why: "error"; error: unknown }
  /** The entry or the rest of the changeset isn't what was checked. */
  | { kind: "stopped"; step: TakeOutStep; view: View; why: "changed" }
  /** Someone is editing the entry's draft in the changeset. */
  | { kind: "stopped"; step: "remove"; view: View; why: "leased"; messages: string[] }
  | { kind: "stopped"; step: "schedule"; view: View; why: "lapse"; lapse: Lapse };

const WRITABLE: readonly string[] = ["open", "in_review", "approved"];

/** Whether a changeset can be written to: it isn't on the schedule, published or abandoned. */
export const isOffSchedule = (view: View): boolean => WRITABLE.includes(view.state);

export const holds = (view: View, entry: string): boolean => view.entries.some((e) => e.id === entry);

/** What an entry is in the changeset: the parts at their revisions, and its structural changes. */
const printOf = (e: Held): string => JSON.stringify([e.id, e.parts.map((p) => `${p.locale ?? "-"}@${p.revision}`).sort(), e.changes.map((c) => `${c.kind}:${c.locale ?? "-"}`).sort()]);

const restOf = (view: View, entry: string): string =>
  view.entries
    .filter((e) => e.id !== entry)
    .map(printOf)
    .sort()
    .join("|");

export class TakeOut {
  readonly #api: AuthoringClient;
  readonly #changeset: string;
  readonly #entry: string;
  readonly #keys = new CallKeys();
  #at = "";
  #version = 0;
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
      if (usedBy.length > 0) return { kind: "blocked", why: "referenced", view, entries: usedBy };
      const children = await this.#children(view);
      if (children.length > 0) return { kind: "blocked", why: "children", view, entries: children };
    }
    this.#at = view.publishAt;
    this.#version = view.version;
    this.#print = printOf(entry);
    this.#rest = restOf(view, this.#entry);
    return { kind: "ready", view, at: view.publishAt, entry, usedBy };
  }

  /** The three steps, from where the changeset is. `removing` false: only schedules it again, with the entry still in it. */
  async run({ removing = true, despiteLease = false, despiteLapse = false, onStep }: { removing?: boolean; despiteLease?: boolean; despiteLapse?: boolean; onStep?: (step: TakeOutStep) => void } = {}): Promise<Outcome> {
    let step: TakeOutStep = "unschedule";
    const begin = (next: TakeOutStep) => {
      step = next;
      onStep?.(next);
    };
    try {
      let view = await this.#read();
      // Scheduled as it should be already: the last answer is what got lost.
      if (this.#reached(view, removing)) return { kind: "done", view };
      if (!isOffSchedule(view)) {
        begin("unschedule");
        const input = { changeset: this.#changeset, version: this.#version };
        view = await this.#write("changesets.unschedule", input, null, (options) => this.#api.call("changesets.unschedule", input, options));
      }
      if (removing && holds(view, this.#entry)) {
        begin("remove");
        if (!this.#asChecked(view)) return { kind: "stopped", step, view, why: "changed" };
        const input = { changeset: this.#changeset, entry: this.#entry };
        const send = (options: AuthoringCallOptions) => this.#api.call("changesets.removeEntry", input, options);
        const { result, token } = await dryRun(send);
        const leased = (result.warnings ?? []).filter((w) => w.code === "leasedBy");
        if (leased.length > 0 && !despiteLease) return { kind: "stopped", step: "remove", view, why: "leased", messages: leased.map((w) => w.message) };
        view = await this.#write("changesets.removeEntry", input, token, send);
      }
      begin("schedule");
      if (!this.#asChecked(view)) return { kind: "stopped", step, view, why: "changed" };
      const input = { changeset: this.#changeset, publishAt: this.#at, contentHash: view.contentHash };
      const send = (options: AuthoringCallOptions) => this.#api.call("changesets.schedule", input, options);
      const { result, token } = await dryRun(send);
      const lapse = lapseOf(result.warnings ?? []);
      if (lapse !== null && !despiteLapse) return { kind: "stopped", step: "schedule", view, why: "lapse", lapse };
      const done = await this.#write("changesets.schedule", input, token, send);
      return { kind: "done", view: done.changeset };
    } catch (error) {
      const view = await this.#read().catch(() => null);
      if (view !== null && mayPass(error) && this.#reached(view, removing)) return { kind: "done", view };
      return { kind: "stopped", step, view, why: "error", error };
    }
  }

  /** The changeset as it is now. */
  #read(): Promise<View> {
    return this.#api.call("changesets.get", { changeset: this.#changeset });
  }

  #reached(view: View, removing: boolean): boolean {
    return view.state === "scheduled" && view.publishAt !== null && Date.parse(view.publishAt) === Date.parse(this.#at) && this.#asChecked(view) && (!removing || !holds(view, this.#entry));
  }

  /** The rest of the changeset is what was checked, and so is the entry while it is in it. */
  #asChecked(view: View): boolean {
    const entry = view.entries.find((e) => e.id === this.#entry);
    return restOf(view, this.#entry) === this.#rest && (entry === undefined || printOf(entry) === this.#print);
  }

  /** The changeset's other entries whose drafts in it refer to the entry. */
  async #usedBy(view: View): Promise<Named[]> {
    const found = new Set<string>();
    let cursor: string | null = null;
    do {
      const page: AuthoringResult<"entries.whereUsed"> = await this.#api.call("entries.whereUsed", { entry: this.#entry, changeset: this.#changeset, limit: 200, ...(cursor !== null ? { cursor } : {}) });
      for (const item of page.items) if (item.from.id !== this.#entry) found.add(item.from.id);
      cursor = page.next ?? null;
    } while (cursor !== null);
    return view.entries.filter((e) => found.has(e.id)).map(({ id, title }) => ({ id, title }));
  }

  /** The pages the changeset creates or moves under the entry. */
  async #children(view: View): Promise<Named[]> {
    const placed = view.entries.filter((e) => e.id !== this.#entry && (e.created || e.changes.some((c) => c.kind === "move")));
    const under = await fewAtATime(placed, async (e) => (await this.#api.call("entries.get", { entry: e.id, changeset: this.#changeset })).sys.parent === this.#entry);
    return placed.filter((_, i) => under[i]).map(({ id, title }) => ({ id, title }));
  }

  async #write<R>(operation: string, input: unknown, token: string | null, send: (options: AuthoringCallOptions) => Promise<R>): Promise<R> {
    try {
      return await send({ idempotencyKey: this.#keys.of(operation, input), ...(token !== null ? { confirmToken: token } : {}) });
    } catch (error) {
      if (dryRunOutdated(error)) this.#keys.forget(operation, input);
      throw error;
    }
  }
}
