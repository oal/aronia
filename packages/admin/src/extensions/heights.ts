// How high each extension's editor was when last shown, so the box that stands in while it loads is as high and the fields
// below stay where they are. A hint of this browser's only: without storage, or the first time, a usual height does.
const STORAGE = "aronia:extension-heights";

let known: { [key: string]: number } | null = null;

function heights(): { [key: string]: number } {
  if (known !== null) return known;
  known = {};
  try {
    const kept: unknown = JSON.parse(localStorage.getItem(STORAGE) ?? "{}");
    if (typeof kept === "object" && kept !== null) for (const [key, height] of Object.entries(kept)) if (typeof height === "number" && height > 0 && height < 4000) known[key] = height;
  } catch {
    // No storage, or something else in it.
  }
  return known;
}

/** The height an editor had last, in CSS pixels. */
export function heightOf(key: string): number | undefined {
  return heights()[key];
}

export function rememberHeight(key: string, height: number): void {
  if (height <= 0 || heights()[key] === height) return;
  heights()[key] = height;
  try {
    localStorage.setItem(STORAGE, JSON.stringify(known));
  } catch {
    // Kept for this page alone.
  }
}

/** For tests only: read the storage again. */
export function resetExtensionHeightsForTests(): void {
  known = null;
}
