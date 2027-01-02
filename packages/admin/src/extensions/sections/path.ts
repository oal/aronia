// The section path as a router splat, shared by the admin's bar and the extension runtime without loading the runtime.

/**
 * The path segments of a section address, as one splat: the segments are joined by `/` and the router encodes
 * them. A segment that would leave the section (`.`, `..`, a slash or a backslash) is refused.
 */
export function sectionSplat(path: readonly string[] | undefined): string {
  if (path === undefined || path.length === 0) return "";
  return path
    .map((segment) => {
      if (segment === "." || segment === ".." || segment.includes("/") || segment.includes("\\")) {
        throw new Error("A section path can't leave the extension's own section.");
      }
      return segment;
    })
    .join("/");
}
