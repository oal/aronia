// What publishing each ticked entry would do, from its own dry run (entries.publish), a few at a time. The answers are the
// core's: ready (with what it publishes and the confirm token), nothing to publish, needs approval, or refused with its
// problems. A person who may write an entry but not publish it is told so by `missingPermission`; the core's rights for
// that entry (entries.get) then say whether asking for approval is theirs to do.
import { useCallback, useEffect, useRef, useState } from "react";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import type { Access } from "../../app.js";
import { mayChangeSomewhere, rightsFor, writes } from "../../model/rights.js";
import { AT_ONCE, dryRun } from "./sharedMove.js";

export type PublishResult = AuthoringResult<"entries.publish">;

export type Check =
  | { kind: "checking" }
  | { kind: "ready"; dry: PublishResult; token: string | null }
  | { kind: "nothing" }
  | { kind: "approval" }
  | { kind: "refused"; error: unknown };

async function checkEntry(api: AuthoringClient, access: Access | undefined, entry: string): Promise<Check> {
  try {
    const { result, token } = await dryRun((options) => api.call("entries.publish", { entry }, options));
    return result.warnings.some((w) => w.code === "nothingToPublish") ? { kind: "nothing" } : { kind: "ready", dry: result, token };
  } catch (error) {
    if (!isAroniaError(error)) return { kind: "refused", error };
    if (error.reason === "approvalRequired") return { kind: "approval" };
    if (error.reason === "missingPermission" && (await mayWrite(api, access, entry))) return { kind: "approval" };
    return { kind: "refused", error };
  }
}

async function mayWrite(api: AuthoringClient, access: Access | undefined, entry: string): Promise<boolean> {
  try {
    const { type, sys } = await api.call("entries.get", { entry });
    return mayChangeSomewhere(access, sys.site, type) && writes(rightsFor(access, sys.site, type, sys.rights));
  } catch {
    return false;
  }
}

export interface Checks {
  of: (entry: string) => Check | undefined;
  /** Runs an entry's dry run (again), after `before` (the open form writing what it holds). */
  run: (entry: string, before?: () => Promise<unknown>) => void;
  clear: () => void;
}

export function useChecks(api: AuthoringClient, access: Access | undefined, onAnswer: (entry: string, check: Check) => void): Checks {
  const [checks, setChecks] = useState<ReadonlyMap<string, Check>>(new Map());
  const queue = useRef<{ entry: string; run: number; before: (() => Promise<unknown>) | undefined }[]>([]);
  const running = useRef(0);
  const latest = useRef(new Map<string, number>());
  const runs = useRef(0);
  const live = useRef({ api, access, onAnswer });
  live.current = { api, access, onAnswer };

  const pump = useCallback(() => {
    while (running.current < AT_ONCE && queue.current.length > 0) {
      const { entry, run, before } = queue.current.shift()!;
      if (latest.current.get(entry) !== run) continue;
      running.current++;
      void (async () => {
        let answer: Check;
        try {
          await before?.();
          answer = await checkEntry(live.current.api, live.current.access, entry);
        } catch (error) {
          answer = { kind: "refused", error };
        }
        running.current--;
        if (latest.current.get(entry) === run) {
          setChecks((now) => new Map(now).set(entry, answer));
          live.current.onAnswer(entry, answer);
        }
        pump();
      })();
    }
  }, []);
  const run = useCallback(
    (entry: string, before?: () => Promise<unknown>) => {
      const id = ++runs.current;
      latest.current.set(entry, id);
      queue.current.push({ entry, run: id, before });
      setChecks((now) => new Map(now).set(entry, { kind: "checking" }));
      pump();
    },
    [pump],
  );
  const clear = useCallback(() => {
    latest.current.clear();
    queue.current = [];
    setChecks(new Map());
  }, []);
  useEffect(() => clear, [clear]);
  return { of: (entry) => checks.get(entry), run, clear };
}
