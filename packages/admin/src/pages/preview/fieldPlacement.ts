// Where the popover of a field open over the page goes (M23): beside its region (right, left, below, above, the first
// side that has room without covering it), inside the window and above the bar, clear of the assistant's window where it
// can be. No side: `null`, and the field opens in a dialog instead.

export interface Box {
  left: number;
  top: number;
  right: number;
  bottom: number;
}

export type Side = "right" | "left" | "below" | "above";

/** Between the region and the popover, and between the popover and the window's edge. */
export const GAP = 14;
export const EDGE = 12;

export interface Placement {
  side: Side;
  left: number;
  top: number;
  /** Whether it covers (part of) the region, after it was kept inside the window. */
  covers: boolean;
}

export function overlaps(a: Box, b: Box): boolean {
  return a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;
}

/** The popover's place on one side of a region, kept inside `within`. */
export function placeOn(side: Side, region: Box, size: { width: number; height: number }, within: Box): Placement {
  const x = side === "right" ? region.right + GAP : side === "left" ? region.left - GAP - size.width : region.left;
  const y = side === "below" ? region.bottom + GAP : side === "above" ? region.top - GAP - size.height : region.top;
  const left = Math.max(within.left + EDGE, Math.min(x, within.right - size.width - EDGE));
  const top = Math.max(within.top + EDGE, Math.min(y, within.bottom - size.height - EDGE));
  return { side, left, top, covers: overlaps({ left, top, right: left + size.width, bottom: top + size.height }, region) };
}

/** The first side with room beside the region, away from `avoid` if any side is; null when there is none. */
export function placeBeside(region: Box, size: { width: number; height: number }, within: Box, avoid: Box | null): Placement | null {
  const places = (["right", "left", "below", "above"] as const).map((side) => placeOn(side, region, size, within)).filter((p) => !p.covers);
  const clear = avoid === null ? undefined : places.find((p) => !overlaps({ left: p.left, top: p.top, right: p.left + size.width, bottom: p.top + size.height }, avoid));
  return clear ?? places[0] ?? null;
}
