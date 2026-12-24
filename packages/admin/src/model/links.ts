// Where the links in reviewed rich text go, in words (docs/spec/13-admin.md#where-a-link-goes): which texts belong to one
// link, and an address as it can be read without being fooled by characters nobody sees.
import type { JsonValue } from "@aronia-cms/client";
import { linkOf, linkKey, type LinkMark } from "./diff.js";
import type { ComponentLike, Mark, RichText } from "@aronia-cms/richtext";

/** What is written instead of itself: control, format and other invisible characters, and spaces. */
const UNSEEN = /[\p{Cc}\p{Cf}\p{Z}\p{Default_Ignorable_Code_Point}]/gu;

/** An address with its invisible characters and spaces percent-encoded, so what is read is where it goes. */
export function visibleAddress(href: string): string {
  return href.replace(UNSEEN, encodeURIComponent);
}

/** The host an address goes to, as the browser reads it (`xn--` for other scripts); one on this host, or no web address, whole. */
export function linkHost(href: string, page: string = window.location.href): string {
  try {
    const url = new URL(href, page);
    const web = url.protocol === "http:" || url.protocol === "https:";
    const relative = !/^\s*[a-z][a-z0-9+.-]*:/i.test(href);
    if (web && !(relative && url.host === new URL(page).host)) return url.host;
  } catch {
    // Not an address the browser reads: as it is written.
  }
  return visibleAddress(href);
}

/** Whether an address reads as the host it goes to: not behind a user name (`https://a@b/`), nor in letters that only look like others. */
export function showsHost(href: string): boolean {
  const host = linkHost(href);
  const address = visibleAddress(href).toLowerCase();
  if (host.toLowerCase() === address) return true;
  const rest = address.replace(/^[a-z][a-z0-9+.-]*:/, "");
  return rest.startsWith(`//${host}`) && /^(?:$|[/?#])/.test(rest.slice(host.length + 2));
}

/** An address as a reviewer reads it: whole, and the host it goes to where that isn't plain from it. */
export function addressWithHost(href: string): string {
  return showsHost(href) ? visibleAddress(href) : `${visibleAddress(href)} → ${linkHost(href)}`;
}

/**
 * What is known of the entries links go to, by id: null for one the reviewer can't read, `failed` for one that couldn't be
 * loaded. `url` is null without an address of its own.
 */
export type LinkTargets = ReadonlyMap<string, { title: string | null; url?: string | null; failed?: boolean } | null>;

/** What an entry without a title to show is called (a message's key): untitled, not the reviewer's to read, or not loaded. */
export function unnamed(known: { failed?: boolean } | null): "entry.untitled" | "diff.unreadableEntry" | "diff.unloadedEntry" {
  if (known === null) return "diff.unreadableEntry";
  return known.failed ? "diff.unloadedEntry" : "entry.untitled";
}

/** Where a link to an entry goes: the entry's address (its id, when it has none), with the link's query and anchor. */
export function entryAddress(ref: { id: string; sys?: unknown }, query: JsonValue | undefined, anchor: JsonValue | undefined, targets?: LinkTargets): string {
  const known = targets?.get(ref.id);
  const stub = (ref.sys as { url?: string | null } | null | undefined)?.url;
  return visibleAddress(((known ? known.url : stub) || ref.id) + linkSuffix(query, anchor));
}

/**
 * One link of a text block: the mark, and the whole text it covers (through bold and other marks inside it). In a diff its
 * text before and after, where both have some: neither is the two run together.
 */
export interface LinkRun {
  mark: LinkMark;
  texts: readonly string[];
}

/** Whether a link's text (in a diff, on each side) is these words. */
export function saysOnly(run: LinkRun, words: string): boolean {
  return run.texts.length > 0 && run.texts.every((text) => text === words);
}

/** For each piece of text that ends a link (the next one isn't the same link's), the link with its whole text; else null. */
export function linkRuns(pieces: readonly { text: string; marks: readonly Mark[]; op?: "same" | "ins" | "del" }[]): (LinkRun | null)[] {
  let before = "";
  let after = "";
  return pieces.map((piece, i) => {
    const mark = linkOf(piece.marks);
    if (mark === null) return null;
    if (piece.op !== "ins") before += piece.text;
    if (piece.op !== "del") after += piece.text;
    const next = pieces[i + 1];
    if (next && linkKey(linkOf(next.marks)) === linkKey(mark)) return null;
    const run = { mark, texts: [before.trim(), after.trim()].filter((text) => text.length > 0) };
    before = "";
    after = "";
    return run;
  });
}

type Node = { type: string; text?: string; marks?: Mark[]; content?: Node[] };

/**
 * A document whose link marks are objects of their own, with the run each one ends (none for a link that goes on in the
 * next text): the renderer is given the mark only, and says where a link goes once.
 */
export function withLinkRuns<C extends ComponentLike>(doc: RichText<C>): { doc: RichText<C>; runs: ReadonlyMap<Mark, LinkRun> } {
  const runs = new Map<Mark, LinkRun>();
  const copy = (node: Node): Node => {
    if (!Array.isArray(node.content)) return node;
    const ends = linkRuns(node.content.map((child) => ({ text: child.text ?? "", marks: child.marks ?? [] })));
    return {
      ...node,
      content: node.content.map((child, i) => {
        if (!linkOf(child.marks ?? [])) return copy(child);
        const marks = child.marks!.map((mark) => ({ ...mark }));
        const end = ends[i];
        if (end) runs.set(linkOf(marks)!, end);
        return { ...child, marks };
      }),
    };
  };
  return { doc: copy(doc as unknown as Node) as unknown as RichText<C>, runs };
}

/** A link's query and anchor as they end an address. */
export function linkSuffix(query: JsonValue | undefined, anchor: JsonValue | undefined): string {
  return (typeof query === "string" && query.length > 0 ? `?${query}` : "") + (typeof anchor === "string" && anchor.length > 0 ? `#${anchor}` : "");
}
