// How often a screen reads again by itself: seldom while the live stream says what changed.
import { useLiveState } from "./LiveProvider.js";

/** In case a hint was lost on the way. */
export const LIVE_POLL_MS = 5 * 60_000;

/** The interval to read again at: 5 minutes while the stream is open, else the one given. */
export function useLivePoll(ms: number): number {
  return useLiveState() === "live" ? LIVE_POLL_MS : ms;
}
