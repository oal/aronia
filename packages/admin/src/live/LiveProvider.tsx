// Live updates (docs/spec/13-admin.md#live-updates): the browser's one stream, and what its hints do to the screens. A hint
// says what to read again, never what it holds. Without the stream every screen reads again by its own timer (`useLivePoll`).
import { useQueryClient, type QueryKey } from "@tanstack/react-query";
import { createContext, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { mayRun, useAccess, useApp, useSessionInfo } from "../app.js";
import { isChangeCount, refreshAfterChange } from "../components/refresh.js";
import { connect, type LiveState } from "./connection.js";
import type { LiveHint } from "./events.js";
import { staleAfter } from "./invalidate.js";
import { follow } from "./leader.js";

export type { LiveState } from "./connection.js";

/** Hints that come together are answered together. */
export const COLLECT_MS = 300;
/** How often at most a list is read again while somebody types. */
export const LISTS_MS = 5000;

type Listener = (hints: readonly LiveHint[]) => void;

/** Tells listeners of hints, collected for a moment. */
class Hints {
  private readonly listeners = new Set<Listener>();
  private waiting: LiveHint[] = [];
  private timer: ReturnType<typeof setTimeout> | undefined;

  add(hint: LiveHint): void {
    this.waiting.push(hint);
    this.timer ??= setTimeout(() => {
      const hints = this.waiting;
      this.clear();
      for (const listener of [...this.listeners]) listener(hints);
    }, COLLECT_MS);
  }

  clear(): void {
    clearTimeout(this.timer);
    this.timer = undefined;
    this.waiting = [];
  }

  listen(listener: Listener): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }
}

const StateContext = createContext<LiveState>("off");
const HintsContext = createContext<Hints | null>(null);

export function LiveProvider({ children }: { children: ReactNode }) {
  const { api, session, config } = useApp();
  const access = useAccess();
  const user = useSessionInfo()?.user.id ?? null;
  const client = useQueryClient();
  const hints = useMemo(() => new Hints(), []);
  const [state, setState] = useState<LiveState>("off");
  const on = config.live && user !== null && access.data !== undefined && mayRun(access.data, "live.stream");
  useEffect(() => {
    if (!on) {
      setState("off");
      return;
    }
    const stop = follow({
      user,
      connect: (since, onHint, onState) =>
        connect({ open: (lastEventId, signal) => api.stream("live.stream", {}, { signal, ...(lastEventId === null ? {} : { lastEventId }) }), renew: () => session.refresh(), onHint, onState, since }),
      onHint: (hint) => hints.add(hint),
      onState: setState,
    });
    return () => {
      stop();
      hints.clear();
    };
  }, [on, user, api, session, hints]);

  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | undefined;
    let last = Number.NEGATIVE_INFINITY;
    const waiting = new Map<string, QueryKey>();
    const readLists = () => {
      timer = undefined;
      last = Date.now();
      for (const queryKey of waiting.values()) void client.invalidateQueries({ queryKey, predicate: (query) => !isChangeCount(query) });
      waiting.clear();
    };
    const forget = hints.listen((collected) => {
      const { all, changed, now, soon } = staleAfter(collected);
      if (all) {
        // (Not what an open form was opened from, as in `refreshAfterChange`: the form reads its entry itself.)
        void client.invalidateQueries({ predicate: ({ queryKey }) => queryKey[0] !== "editor" });
        return;
      }
      for (const changeset of changed) void refreshAfterChange(client, changeset);
      for (const queryKey of now) void client.invalidateQueries({ queryKey });
      for (const queryKey of soon) waiting.set(queryKey.join("|"), queryKey);
      if (waiting.size > 0) timer ??= setTimeout(readLists, Math.max(0, last + LISTS_MS - Date.now()));
    });
    return () => {
      forget();
      clearTimeout(timer);
    };
  }, [hints, client]);

  return (
    <HintsContext.Provider value={hints}>
      <StateContext.Provider value={state}>{children}</StateContext.Provider>
    </HintsContext.Provider>
  );
}

/** How the live stream is. Screens say nothing about it: without it they read again more often. */
export function useLiveState(): LiveState {
  return useContext(StateContext);
}

/**
 * Calls `callback` once for each group of hints, with those `match` takes. After a `reset`, or a `ready` that says something was missed, it is called
 * without any: anything may have changed.
 */
export function useHints(match: (hint: LiveHint) => boolean, callback: (matched: readonly LiveHint[]) => void): void {
  const hints = useContext(HintsContext);
  const now = useRef({ match, callback });
  now.current = { match, callback };
  useEffect(
    () =>
      hints?.listen((collected) => {
        const matched = collected.filter((hint) => now.current.match(hint));
        const missed = collected.some((hint) => hint.kind === "reset" || (hint.kind === "ready" && hint.changed));
        if (matched.length > 0 || missed) now.current.callback(missed ? [] : matched);
      }),
    [hints],
  );
}
