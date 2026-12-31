// Shared drafts that are scheduled or wait for approval together, through a changeset of their own
// (docs/spec/13-admin.md#publishing): the changeset is made, each entry's shared draft moves into it
// (changesets.addEntry with move, and the revision that was checked; after a dry run whose leasedBy warnings are shown first),
// an end time is set in it, and then it is scheduled, sent for review or published. Every write carries an idempotency key, the same one when the same call is tried again.
// A step that fails keeps what the earlier ones made, so running it again goes on from there. It holds no rule: each
// step is the core's to refuse.
import type { AuthoringCallOptions, AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { isAroniaError } from "@aronia-cms/client";
import { captureDryRun, confirmed, dryRunOutdated } from "../../confirmation.js";
import type { MatchedWarning } from "../matchedWarnings.js";

/** What happens to the changeset once every entry is in it. */
export type Goal = { kind: "review"; comment: string } | { kind: "schedule"; at: string; despiteLapse: boolean } | { kind: "publish" };

/** When an entry is taken off the site again, set in the changeset: null cancels the time it has. `locales` null: the whole entry. */
export interface End {
  entry: string;
  at: string | null;
  locales: readonly string[] | null;
}

/** An entry with the revision its shared draft had when it was checked. */
export interface EntryToMove {
  entry: string;
  /** Its parts to move (`invariant`, or a language), whose newest revision it is; null for all of them. */
  parts?: readonly string[] | null;
  revision: number | null;
  /** What to say of its languages before anything moves, beside the core's own warnings. */
  notices?: readonly MatchedWarning[];
}

export type StepName = "create" | "move" | "end" | Goal["kind"];

/** Someone else holds an edit lease on what is about to move. */
export interface LeaseWarning {
  entry: string;
}

export type MoveOutcome =
  | { kind: "done" }
  | { kind: "leased"; warnings: LeaseWarning[]; notices?: readonly MatchedWarning[] }
  | { kind: "noticed"; warnings: readonly MatchedWarning[] }
  /** Scheduled for later than the person's roles from an identity provider count: whether signing in again helps. */
  | { kind: "lapse"; lapse: Lapse };

export type Lapse = "signIn" | "removed";

/** Whether a schedule's warnings say that the person's right to publish won't count when it is due, and whether signing in helps. */
export function lapseOf(warnings: readonly { readonly code: string }[]): Lapse | null {
  if (warnings.some((w) => w.code === "providerRemoved")) return "removed";
  return warnings.some((w) => w.code === "providerRolesLapse") ? "signIn" : null;
}

/** A failure that says nothing about the call: no answer arrived, or one that says to try again. The call may have gone through. */
export function mayPass(error: unknown): boolean {
  return !isAroniaError(error) || error.status >= 500 || error.status === 429;
}

/** How many dry runs are on their way at once. */
export const AT_ONCE = 3;

/** Runs `work` for each item, a few at a time, and answers in the items' order. The first failure is thrown. */
export async function fewAtATime<T, R>(items: readonly T[], work: (item: T) => Promise<R>): Promise<R[]> {
  const results: R[] = [];
  let next = 0;
  const worker = async () => {
    while (next < items.length) {
      const at = next++;
      try {
        results[at] = await work(items[at]!);
      } catch (error) {
        next = items.length;
        throw error;
      }
    }
  };
  await Promise.all(Array.from({ length: Math.min(AT_ONCE, items.length) }, worker));
  return results;
}

/** Idempotency keys by call: the same call has the same key until its answer says to start over. */
export class CallKeys {
  readonly #keys = new Map<string, string>();

  of(operation: string, input: unknown): string {
    const id = `${operation} ${JSON.stringify(input)}`;
    const known = this.#keys.get(id);
    if (known !== undefined) return known;
    const key = typeof crypto.randomUUID === "function" ? crypto.randomUUID() : `${Date.now()}-${Math.random().toString(16).slice(2)}`;
    this.#keys.set(id, key);
    return key;
  }

  forget(operation: string, input: unknown): void {
    this.#keys.delete(`${operation} ${JSON.stringify(input)}`);
  }
}

export class SharedMove {
  readonly #api: AuthoringClient;
  readonly #keys = new CallKeys();
  /** The changeset made for this, once it is. */
  changeset: { id: string; title: string } | null = null;
  /** The entries whose shared draft is in it. */
  readonly moved = new Set<string>();
  /** The step that failed last, and the entry it was about. */
  failed: { step: StepName; entry: string | null } | null = null;
  /** The last step got no answer, and the changeset couldn't be read either: it may have gone through. */
  unsure = false;
  #goal: Goal | null = null;
  #version = 0;
  /** It stopped with nothing moved: closing drops the changeset, which has at most an end time in it. */
  #stoppedEmpty = false;
  /** The end time it has by now, as it was sent. */
  #ended: string | null = null;
  /** The entry whose end time was to go in it. */
  #endOf: string | null = null;

  constructor(api: AuthoringClient) {
    this.#api = api;
  }

  /** Goes through the steps that aren't done, throwing what the core refuses (`failed` says which step). */
  async run(entries: readonly EntryToMove[], title: string, goal: Goal, moveAnyway = false, end: End | null = null): Promise<MoveOutcome> {
    this.failed = null;
    this.#stoppedEmpty = false;
    this.#endOf = end?.entry ?? null;
    const changeset = await this.#step("create", null, () => this.#create(title));
    const waiting = entries.filter((e) => !this.moved.has(e.entry));
    // Each move's dry run comes before the first move, so an entry saved since it was checked stops it with nothing moved.
    try {
      const checked = await fewAtATime(waiting, (e) => this.#step("move", e.entry, () => this.#leases(changeset, e)));
      const warnings = checked.flatMap((one) => one.leased);
      const notices = checked.flatMap((one) => one.notices);
      if (!moveAnyway && warnings.length > 0) {
        this.#stoppedEmpty = this.moved.size === 0;
        return { kind: "leased", warnings, notices };
      }
      if (!moveAnyway && notices.length > 0) {
        this.#stoppedEmpty = this.moved.size === 0;
        return { kind: "noticed", warnings: notices };
      }
    } catch (error) {
      this.#stoppedEmpty = this.moved.size === 0 && savedSince(error);
      throw error;
    }
    for (const e of waiting) await this.#step("move", e.entry, () => this.#move(changeset, e));
    if (end !== null)
      try {
        await this.#step("end", end.entry, () => this.#end(changeset, end));
      } catch (error) {
        this.#stoppedEmpty = this.moved.size === 0;
        throw error;
      }
    this.#goal = goal;
    return this.#step(goal.kind, null, async () => {
      try {
        const outcome = await this.#finish(changeset, goal);
        this.unsure = false;
        return outcome;
      } catch (error) {
        // The answer may be what got lost: the changeset says whether it went through.
        if (mayPass(error) && (await this.wentThrough())) return { kind: "done" };
        this.#stoppedEmpty = this.moved.size === 0;
        throw error;
      }
    });
  }

  /** Whether the changeset is already where the last step was to bring it, as it is now. */
  async wentThrough(): Promise<boolean> {
    if (this.changeset === null || this.#goal === null) return false;
    try {
      const view = await this.#api.call("changesets.get", { changeset: this.changeset.id });
      this.unsure = false;
      return reached(view, this.#goal);
    } catch {
      this.unsure = true;
      return false;
    }
  }

  /** What the last step was for. */
  get goal(): Goal | null {
    return this.#goal;
  }

  /** A changeset that nothing moved into goes again: after a lease warning, an entry saved since, or an end time that was refused. */
  async dropIfEmpty(): Promise<string | null> {
    const made = this.changeset;
    if (made === null || !this.#stoppedEmpty || this.moved.size > 0) return null;
    try {
      // An end time in it made it another version, and it may have been sent after all.
      if (this.#goal !== null || this.failed?.step === "end") {
        const now = await this.#api.call("changesets.get", { changeset: made.id });
        // Written in meanwhile, by a colleague or in another tab: it stays, with what they wrote.
        if (now.state !== "open" || !now.entries.every((e) => e.id === this.#endOf && e.parts.length === 0 && e.changes.every((c) => c.kind === "publishUntil"))) return null;
        this.#version = now.version;
      }
    } catch {
      return null;
    }
    this.#stoppedEmpty = false;
    this.changeset = null;
    this.#ended = null;
    // The next one is another changeset, though it is asked for with the same words.
    this.#keys.forget("changesets.create", { title: made.title });
    try {
      const input = { changeset: made.id, version: this.#version };
      const send = (options: AuthoringCallOptions) => this.#api.call("changesets.abandon", input, options);
      await this.#write("changesets.abandon", input, (await captureDryRun(send)).token, send);
    } catch {
      // It stays in the list of changesets, empty, where it can be abandoned.
    }
    return made.id;
  }

  async #create(title: string): Promise<string> {
    if (this.changeset === null) {
      const made = await this.#write("changesets.create", { title }, null, (options) => this.#api.call("changesets.create", { title }, options));
      this.changeset = { id: made.id, title };
      this.#version = made.version;
    }
    return this.changeset.id;
  }

  async #leases(changeset: string, move: EntryToMove): Promise<{ leased: LeaseWarning[]; notices: MatchedWarning[] }> {
    const { result } = await captureDryRun((options) => this.#api.call("changesets.addEntry", moveInput(changeset, move), options));
    const warnings = result.warnings ?? [];
    return {
      leased: warnings.filter((w) => w.code === "leasedBy").map(() => ({ entry: move.entry })),
      notices: [...(move.notices ?? []), ...warnings.filter((w) => w.code === "languagesEntered" || w.code === "textsLost").map((w) => ({ code: w.code, path: w.path, message: w.message, locales: w.locales }))],
    };
  }

  // Its own dry run, right before: the entry moved before this one changed the changeset that a token names.
  async #move(changeset: string, move: EntryToMove): Promise<void> {
    const input = moveInput(changeset, move);
    const send = (options: AuthoringCallOptions) => this.#api.call("changesets.addEntry", input, options);
    await this.#write("changesets.addEntry", input, (await captureDryRun(send)).token, send);
    this.moved.add(move.entry);
  }

  async #end(changeset: string, { entry, at, locales }: End): Promise<void> {
    const input = { entry, publishUntil: at, changeset, ...(locales ? { locales: [...locales] } : {}) };
    const id = JSON.stringify(input);
    if (this.#ended === id) return;
    const send = (options: AuthoringCallOptions) => this.#api.call("entries.setPublishUntil", input, options);
    await this.#write("entries.setPublishUntil", input, (await captureDryRun(send)).token, send);
    this.#ended = id;
  }

  async #finish(changeset: string, goal: Goal): Promise<MoveOutcome> {
    if (goal.kind === "review") {
      const input = { changeset, ...(goal.comment ? { comment: goal.comment } : {}) };
      await this.#write("changesets.requestReview", input, null, (options) => this.#api.call("changesets.requestReview", input, options));
      return { kind: "done" };
    }
    // Read as it is now. Done already, when the answer to the last try is what got lost.
    const view = await this.#api.call("changesets.get", { changeset });
    if (reached(view, goal)) return { kind: "done" };
    if (goal.kind === "publish") {
      const input = { changeset, contentHash: view.contentHash };
      const send = (options: AuthoringCallOptions) => this.#api.call("changesets.publish", input, options);
      await this.#write("changesets.publish", input, (await captureDryRun(send)).token, send);
      return { kind: "done" };
    }
    const input = { changeset, publishAt: goal.at, contentHash: view.contentHash };
    const send = (options: AuthoringCallOptions) => this.#api.call("changesets.schedule", input, options);
    const { result, token } = await captureDryRun(send);
    const lapse = lapseOf(result.warnings ?? []);
    if (lapse !== null && !goal.despiteLapse) return { kind: "lapse", lapse };
    await this.#write("changesets.schedule", input, token, send);
    return { kind: "done" };
  }

  async #step<T>(step: StepName, entry: string | null, work: () => Promise<T>): Promise<T> {
    try {
      return await work();
    } catch (error) {
      this.failed ??= { step, entry };
      throw error;
    }
  }

  async #write<R>(operation: string, input: unknown, token: string | null, send: (options: AuthoringCallOptions) => Promise<R>): Promise<R> {
    try {
      return await send(confirmed(token, { idempotencyKey: this.#keys.of(operation, input) }));
    } catch (error) {
      if (dryRunOutdated(error)) this.#keys.forget(operation, input);
      throw error;
    }
  }
}

/** Whether a changeset is where a goal brings it. */
function reached(view: AuthoringResult<"changesets.get">, goal: Goal): boolean {
  if (goal.kind === "review") return view.state === "in_review";
  if (goal.kind === "publish") return view.state === "published";
  return view.state === "scheduled" && view.publishAt !== null && Date.parse(view.publishAt) === Date.parse(goal.at);
}

/** An entry's shared draft is as it was checked until this says otherwise (null: its revision isn't known). */
const moveInput = (changeset: string, { entry, parts, revision }: EntryToMove) => ({ changeset, entry, ...(parts ? { parts: [...parts] } : {}), move: true, ...(revision === null ? {} : { baseRevision: revision }) });

/** The shared draft was written after the revision that was checked. */
export function savedSince(error: unknown): boolean {
  return isAroniaError(error) && error.reason === "revisionMismatch";
}
