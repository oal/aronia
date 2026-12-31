// The step-up round trip, shared by every page the core asks for one (docs/spec/09-security.md#approvals): approving a
// request or a schema plan, a destructive job, People, and passkeys. What the person was doing is kept in this tab under a random nonce, as theirs
// (model/intents.ts), and the return URL carries the nonce alone, so a link this tab never made does nothing. Whether a
// step-up is needed is the core's to say.
import { useContext, useEffect, useRef } from "react";
import { isAroniaError } from "@aronia-cms/client";
import { useSessionInfo } from "./app.js";
import { ShellContext } from "./components/frame.js";

/** The step-up page a refusal names, when a step-up is what it asks for; else null. */
export function stepUpLink(error: unknown): string | null {
  if (!isAroniaError(error, "refused") || error.reason !== "stepUpRequired") return null;
  const link = error.extensions["stepUp"];
  return typeof link === "string" ? link : null;
}

/**
 * The step-up page the problem names, coming back with `?resume=<nonce>` (and nothing else of the intent): to the page
 * the problem names, or to `back` (a path under the host, with its query: the review's).
 */
export function stepUpWithResume(stepUp: string, nonce: string, origin: string, back: string | null = null): string {
  const url = new URL(stepUp, origin);
  const named = url.searchParams.get("return") ?? "/admin/";
  const [path, query] = (back ?? named.split("?")[0] ?? "/admin/").split("?");
  const params = new URLSearchParams(back === null ? "" : (query ?? ""));
  params.delete("resume");
  params.set("resume", nonce);
  url.searchParams.set("return", `${path}?${params.toString()}`);
  return url.pathname + url.search;
}

/**
 * Runs `act` once with the address's `resume` nonce and who is signed in, as soon as the page is `ready` for it and the
 * session has said who that is: taking what was kept clears it, so taking it earlier would lose it for its own person. `act`
 * says whether something was kept: when nothing was (too old, somebody else's), the frame says that nothing was done.
 */
export function useResume(resume: string | null, ready: boolean, act: (nonce: string, user: string) => boolean) {
  const { lapsed } = useContext(ShellContext);
  const user = useSessionInfo()?.user.id ?? null;
  const done = useRef(false);
  const latest = useRef(act);
  latest.current = act;
  useEffect(() => {
    if (resume === null || user === null || !ready || done.current) return;
    done.current = true;
    if (!latest.current(resume, user)) lapsed();
  }, [resume, user, ready, lapsed]);
}
