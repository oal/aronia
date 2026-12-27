// What publishing each ticked entry would do, from its own dry run (entries.publish), a few at a time. The answers are the
// core's: ready (with what it publishes and the confirm token), nothing to publish, needs approval, refused with its
// problems, or refused only because an entry it needs isn't live yet (`waits`: ticked together, the changeset's publish
// judges them). A person who may write an entry but not publish it is told so by `missingPermission`; the core's rights for
// that entry (entries.get) then say whether asking for approval is theirs to do. Each is asked again right before anything
// moves (`again`), and `sameAnswer` says whether it is still what was shown.
import { useCallback, useEffect, useRef, useState } from "react";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import type { Access } from "../../app.js";
import { mayChangeSomewhere, rightsFor, writes } from "../../model/rights.js";
import { AT_ONCE, dryRun, fewAtATime, mayPass } from "./sharedMove.js";

export type PublishResult = AuthoringResult<"entries.publish">;

export type Check =
  | { kind: "checking" }
  | { kind: "ready"; dry: PublishResult; token: string | null }
  | { kind: "nothing" }
  /** The draft's revision (null: not read): there is no dry run to show, so a change is seen by it. */
  | { kind: "approval"; revision: number | null }
  | { kind: "waits"; needs: readonly string[]; revision: number | null }
  | { kind: "refused"; error: unknown }
  /** No answer, or one that says to try later: it says nothing about the entry. */
  | { kind: "failed"; error: unknown }
  /** What is typed in the open form isn't saved, so there is nothing to check yet. */
  | { kind: "unsaved" };

/**
 * The entries that must be live for this one to be, when a refusal is about nothing else: each error's `target`, or for a
 * page's parent the entry the problem's fix publishes. Null for any other refusal, or one that doesn't name them.
 */
export function neededBy(error: unknown): readonly string[] | null {
  if (!isAroniaError(error) || error.fieldErrors.length === 0) return null;
  const parent = error.fix?.operation === "entries.publish" ? error.fix.input["entry"] : undefined;
  const needs = error.fieldErrors.map((e) => (e.code === "requiredRefNotLive" ? e.target : e.code === "parentNotLive" ? (e.target ?? parent) : undefined));
  return needs.every((n): n is string => typeof n === "string") ? [...new Set(needs)] : null;
}

/** What a check showed, to compare with the same entry's next one. */
function shown(check: Check): string {
  if (check.kind === "ready") {
    const { changes, published } = check.dry;
    return JSON.stringify([check.kind, changes, (published?.parts ?? []).map((p) => p.locale), (published?.routes ?? []).map((r) => [r.site, r.locale, r.path])]);
  }
  if (check.kind === "approval") return JSON.stringify([check.kind, check.revision]);
  return check.kind === "waits" ? JSON.stringify([check.kind, check.needs, check.revision]) : check.kind;
}

export function sameAnswer(before: Check | undefined, now: Check): boolean {
  return before !== undefined && shown(before) === shown(now);
}

async function checkEntry(api: AuthoringClient, access: Access | undefined, entry: string): Promise<Check> {
  try {
    const { result, token } = await dryRun((options) => api.call("entries.publish", { entry }, options));
    return result.warnings.some((w) => w.code === "nothingToPublish") ? { kind: "nothing" } : { kind: "ready", dry: result, token };
  } catch (error) {
    if (mayPass(error)) return { kind: "failed", error };
    if (!isAroniaError(error)) return { kind: "refused", error };
    const needs = neededBy(error);
    if (needs !== null) return { kind: "waits", needs, revision: (await read(api, access, entry))?.revision ?? null };
    if (error.reason !== "approvalRequired" && error.reason !== "missingPermission") return { kind: "refused", error };
    const now = await read(api, access, entry);
    if (error.reason === "missingPermission" && !now?.writes) return { kind: "refused", error };
    return { kind: "approval", revision: now?.revision ?? null };
  }
}

/** The draft's revision, and whether the person may write the entry. */
async function read(api: AuthoringClient, access: Access | undefined, entry: string): Promise<{ revision: number; writes: boolean } | null> {
  try {
    const { type, sys } = await api.call("entries.get", { entry });
    return { revision: sys.revision, writes: mayChangeSomewhere(access, sys.site, type) && writes(rightsFor(access, sys.site, type, sys.rights)) };
  } catch {
    return null;
  }
}

export interface Checks {
  of: (entry: string) => Check | undefined;
  /** Runs an entry's dry run (again), after `before`: the open form writing what it holds, and whether all of it is saved. */
  run: (entry: string, before?: () => Promise<boolean>) => void;
  /** Runs these entries' dry runs again and shows the answers: which aren't what was shown before, and whether one got none. */
  again: (entries: readonly string[]) => Promise<{ changed: string[]; failed: boolean; of: ReadonlyMap<string, Check> }>;
  /** Shows that the open form's text isn't saved. */
  unsaved: (entry: string) => void;
  clear: () => void;
}

export function useChecks(api: AuthoringClient, access: Access | undefined, onAnswer: (answers: ReadonlyMap<string, Check>) => void): Checks {
  const [checks, setChecks] = useState<ReadonlyMap<string, Check>>(new Map());
  const queue = useRef<{ entry: string; run: number; before: (() => Promise<boolean>) | undefined }[]>([]);
  const running = useRef(0);
  const latest = useRef(new Map<string, number>());
  const runs = useRef(0);
  const live = useRef({ api, access, onAnswer });
  live.current = { api, access, onAnswer };

  const show = useCallback((answers: ReadonlyMap<string, Check>) => {
    setChecks((now) => new Map([...now, ...answers]));
    live.current.onAnswer(answers);
  }, []);
  const pump = useCallback(() => {
    while (running.current < AT_ONCE && queue.current.length > 0) {
      const { entry, run, before } = queue.current.shift()!;
      if (latest.current.get(entry) !== run) continue;
      running.current++;
      void (async () => {
        let answer: Check;
        try {
          const saved = before === undefined || (await before());
          answer = saved ? await checkEntry(live.current.api, live.current.access, entry) : { kind: "unsaved" };
        } catch (error) {
          answer = { kind: "failed", error };
        }
        running.current--;
        if (latest.current.get(entry) === run) {
          show(new Map([[entry, answer]]));
        }
        pump();
      })();
    }
  }, [show]);
  const run = useCallback(
    (entry: string, before?: () => Promise<boolean>) => {
      const id = ++runs.current;
      latest.current.set(entry, id);
      queue.current.push({ entry, run: id, before });
      setChecks((now) => new Map(now).set(entry, { kind: "checking" }));
      pump();
    },
    [pump],
  );
  const again = useCallback(
    async (entries: readonly string[]) => {
      const answers = new Map<string, Check>();
      await fewAtATime(entries, async (entry) => answers.set(entry, await checkEntry(live.current.api, live.current.access, entry)));
      const changed = entries.filter((entry) => answers.get(entry)!.kind !== "failed" && !sameAnswer(checks.get(entry), answers.get(entry)!));
      show(answers);
      return { changed, failed: [...answers.values()].some((a) => a.kind === "failed"), of: answers };
    },
    [checks, show],
  );
  const unsaved = useCallback((entry: string) => show(new Map([[entry, { kind: "unsaved" }]])), [show]);
  const clear = useCallback(() => {
    latest.current.clear();
    queue.current = [];
    setChecks(new Map());
  }, []);
  useEffect(() => clear, [clear]);
  return { of: (entry) => checks.get(entry), run, again, unsaved, clear };
}
