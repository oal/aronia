// One live stream for each browser and person: the tab that holds the lock connects, and passes what it hears to the others.
// When it closes, the browser gives the lock to the next tab. Where a browser has no locks or no BroadcastChannel, each tab
// has a stream of its own.
import type { LiveState } from "./connection.js";
import type { LiveHint } from "./events.js";

type Message =
  | { kind: "hint"; hint: LiveHint; id: string | null }
  | { kind: "state"; state: LiveState; id: string | null }
  /** A tab that just opened asks how the stream is. */
  | { kind: "ask" };

/** How often the leading tab tells the others that it is there. */
export const LEADER_BEAT_MS = 10_000;
/** How long a following tab hears nothing before it treats the stream as down and polls again (a hidden tab's timers may be slowed to about a minute). */
export const LEADER_SILENT_MS = 90_000;

export interface LeaderOptions {
  user: string;
  /** Opens the stream; returns how to close it. */
  connect: (since: string | null, onHint: (hint: LiveHint, id: string | null) => void, onState: (state: LiveState) => void) => () => void;
  onHint: (hint: LiveHint) => void;
  onState: (state: LiveState) => void;
}

/** Follows the browser's live stream, as its leader or from the tab that is. Returns how to stop. */
export function follow({ user, connect, onHint, onState }: LeaderOptions): () => void {
  const name = `aronia-live:${user}`;
  const locks = typeof navigator === "undefined" ? undefined : ((navigator.locks as LockManager | null | undefined) ?? undefined);
  let channel: BroadcastChannel | null = null;
  try {
    channel = typeof BroadcastChannel === "function" && locks !== undefined ? new BroadcastChannel(name) : null;
  } catch {
    channel = null;
  }
  if (channel === null || locks === undefined) {
    return connect(null, onHint, onState);
  }
  const { post, close } = poster(channel);
  let last: string | null = null;
  let state: LiveState = "connecting";
  let leading = false;
  let disconnect: (() => void) | null = null;
  let over = false;
  let letGo: () => void = () => {};
  let beat: ReturnType<typeof setInterval> | undefined;
  let silent: ReturnType<typeof setTimeout> | undefined;
  const stop = new AbortController();
  const said = (next: LiveState) => {
    state = next;
    onState(next);
  };
  const heardFromLeader = () => {
    clearTimeout(silent);
    silent = setTimeout(() => {
      if (!over && !leading) said("down");
    }, LEADER_SILENT_MS);
  };
  channel.onmessage = ({ data }: MessageEvent<Message | null>) => {
    if (over || data === null || typeof data !== "object") return;
    if (data.kind === "ask") {
      if (leading) post({ kind: "state", state, id: last });
      return;
    }
    if (leading) return;
    heardFromLeader();
    if (data.id !== null) last = data.id;
    if (data.kind === "state") said(data.state);
    else onHint(data.hint);
  };
  const lead = () => {
    leading = true;
    clearTimeout(silent);
    disconnect = connect(
      last,
      (hint, id) => {
        if (id !== null) last = id;
        onHint(hint);
        post({ kind: "hint", hint, id });
      },
      (next) => {
        said(next);
        post({ kind: "state", state: next, id: last });
      },
    );
    beat = setInterval(() => post({ kind: "state", state, id: last }), LEADER_BEAT_MS);
  };
  said("connecting");
  heardFromLeader();
  post({ kind: "ask" });
  locks
    .request(name, { signal: stop.signal }, () => {
      if (over) return undefined;
      lead();
      return new Promise<void>((resolve) => {
        letGo = resolve;
      });
    })
    .catch(() => {
      // Stopped while waiting; or the browser refuses locks here, so this tab has a stream of its own.
      if (!over && !leading) lead();
    });
  return () => {
    over = true;
    clearTimeout(silent);
    clearInterval(beat);
    stop.abort();
    disconnect?.();
    letGo();
    close();
  };
}

function poster(channel: BroadcastChannel): { post: (message: Message) => void; close: () => void } {
  return {
    post: (message) => {
      try {
        channel.postMessage(message);
      } catch {
        // The other tabs read again by themselves.
      }
    },
    close: () => channel.close(),
  };
}
