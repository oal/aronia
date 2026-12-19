// Scrolling two frames together (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): where the person scrolled one frame
// (`aronia:scroll`, which its overlay says only after their own gesture there) goes to the other as `aronia:scrollTo`, while
// Scroll together is on and both frames show. Its overlay goes there at once and says nothing back, so the frames never
// echo. Holds no rule.
import type { PreviewChannel, ScrollPosition } from "../../editor/preview/link.js";

/** Which frame said it scrolled. */
export type CompareSide = "before" | "after";

/** Sends a frame's position to the other frame; whether it was sent (Scroll together on, the other overlay compares). */
export function relayScroll(from: CompareSide, position: ScrollPosition, frames: { before: PreviewChannel | null; after: PreviewChannel | null }, together: boolean): boolean {
  if (!together) return false;
  const other = from === "before" ? frames.after : frames.before;
  return other?.scrollTo(position) ?? false;
}
