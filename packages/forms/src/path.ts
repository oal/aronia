// A same-origin path for redirects and for the form's page field, as Aronia.Razor.PreviewRules.IsLocalPath has it.

/**
 * Whether a text is a path on whatever origin it is read against, and stays one when a URL parser normalizes it:
 * one leading `/`, no `//`, backslash, control character or dot segment (also `%2e`, which a URL parser turns into a dot).
 */
export function isLocalPath(value: string): boolean {
  if (typeof value !== "string" || !value.startsWith("/") || value.startsWith("//")) return false;
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    if (value[i] === "\\" || code < 0x20 || code === 0x7f) return false;
  }
  const path = value.split(/[?#]/, 1)[0] ?? "";
  return !path.split("/").some((segment) => {
    const plain = segment.replace(/%2e/gi, ".");
    return plain === "." || plain === "..";
  });
}

/** A same-origin path to redirect to, or `/` for anything else. */
export function safeRedirectPath(value: string | null | undefined): string {
  return typeof value === "string" && value.length <= 2048 && isLocalPath(value) ? value : "/";
}
