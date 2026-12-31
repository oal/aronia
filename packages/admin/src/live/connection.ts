// One live stream, kept open: it goes on from the last event it saw, waits longer after each failure, and asks for a new
// token when the host says that the old one ended.
import { SignInRequired } from "../session.js";
import { parseHint, type LiveHint } from "./events.js";
import { readEvents } from "./sse.js";

/** `off`: this host, or this person, has no stream. */
export type LiveState = "live" | "connecting" | "down" | "off";

/** How long to wait before each new try; the last one repeats. */
export const WAITS_MS: readonly number[] = [1000, 2000, 5000, 15_000, 30_000];

/** The host sends something every 15 seconds. After this long without anything the connection is dead. */
export const SILENT_MS = 50_000;

export interface ConnectionOptions {
  open: (lastEventId: string | null, signal: AbortSignal) => Promise<Response>;
  /** Asks for a new token. */
  renew: () => Promise<unknown>;
  onHint: (hint: LiveHint, id: string | null) => void;
  onState: (state: LiveState) => void;
  /** The last event another tab passed on, to go on from. */
  since?: string | null;
}

/** Opens the stream and keeps it open until the returned function is called. */
export function connect({ open, renew, onHint, onState, since = null }: ConnectionOptions): () => void {
  const stop = new AbortController();
  let last = since;
  let failures = 0;
  let wake: (() => void) | null = null;
  const pause = (ms: number) =>
    new Promise<void>((resolve) => {
      const done = () => {
        clearTimeout(timer);
        wake = null;
        resolve();
      };
      const timer = setTimeout(done, ms);
      wake = done;
    });
  const once = async (): Promise<{ expired: boolean }> => {
    const attempt = new AbortController();
    const abort = () => attempt.abort();
    stop.signal.addEventListener("abort", abort, { once: true });
    let silent = setTimeout(abort, SILENT_MS);
    const heard = () => {
      clearTimeout(silent);
      silent = setTimeout(abort, SILENT_MS);
    };
    let expired = false;
    try {
      const response = await open(last, attempt.signal);
      heard();
      await readEvents(
        response,
        (name, data, id) => {
          if (stop.signal.aborted) return;
          if (id !== null) last = id;
          const hint = parseHint(name, data);
          if (hint === null) return;
          if (hint.kind === "expired") expired = true;
          if (hint.kind === "ready") {
            failures = 0;
            onState("live");
          }
          onHint(hint, id);
        },
        heard,
      );
    } finally {
      clearTimeout(silent);
      stop.signal.removeEventListener("abort", abort);
    }
    return { expired };
  };
  const online = () => wake?.();
  if (typeof window !== "undefined") window.addEventListener("online", online);
  void (async () => {
    onState("connecting");
    while (!stop.signal.aborted) {
      try {
        const { expired } = await once();
        if (stop.signal.aborted) return;
        if (expired) await renew();
      } catch (error) {
        // The page is on its way to the sign-in page.
        if (error instanceof SignInRequired) return;
      }
      if (stop.signal.aborted) return;
      onState("down");
      await pause(WAITS_MS[Math.min(failures, WAITS_MS.length - 1)]!);
      failures++;
    }
  })();
  return () => {
    stop.abort();
    wake?.();
    if (typeof window !== "undefined") window.removeEventListener("online", online);
  };
}
