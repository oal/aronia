// Rich text as a reviewer or the assistant's reader sees it (docs/spec/13-admin.md#where-a-link-goes): as the site renders it,
// with where each link goes written after it, since its text can say anything. Holds no rule about links.
import { RichText, type RichTextMarks } from "@aronia-cms/react";
import { isSafeHref, type Mark, type RichText as RichTextValue } from "@aronia-cms/richtext";
import { createContext, useContext, useMemo, type ReactNode } from "react";
import { useI18n } from "../i18n/i18n.js";
import type { LinkMark } from "../model/diff.js";
import { addressWithHost, linkHost, linkSuffix, showsHost, withLinkRuns, type LinkRun } from "../model/links.js";

/** An entry's title by its id, where the page has read it. */
export type EntryTitles = ReadonlyMap<string, { title: string | null } | null>;

/** A link's text: an external one opens in a new tab; an internal one names its entry in the tooltip. */
export function ReviewLink({ mark, children }: { mark: LinkMark; children: ReactNode }) {
  const { t } = useI18n();
  if (mark.attrs.kind === "internal") {
    const { ref, query, anchor } = mark.attrs;
    return (
      <span className="internal-link" title={t("diff.linksTo", { id: ref.id }) + linkSuffix(query, anchor)}>
        {children}
      </span>
    );
  }
  if (!isSafeHref(mark.attrs.href)) return <>{children}</>;
  return (
    <a className="review-link" href={mark.attrs.href} target="_blank" rel="noreferrer noopener">
      {children}
    </a>
  );
}

/**
 * Where a link goes, after its text: an external one's whole address (or its host, `show="host"`), an internal one's entry
 * with the query and anchor, and the link's title; then that it opens in a new tab. Nothing when the text says it already.
 */
export function LinkNote({ run, titles, show = "address" }: { run: LinkRun; titles?: EntryTitles | undefined; show?: "address" | "host" }) {
  const { t } = useI18n();
  const { attrs } = run.mark;
  const text = run.text.trim();
  const said: string[] = [];
  if (attrs.kind === "external") {
    const where = show === "host" ? linkHost(attrs.href) : addressWithHost(attrs.href);
    if (text !== where && !(text === attrs.href && showsHost(attrs.href))) said.push(where);
  } else {
    const sys = attrs.ref.sys as { title?: string | null } | undefined;
    const title = titles?.get(attrs.ref.id)?.title ?? sys?.title ?? "";
    const where = [title === text ? "" : title, linkSuffix(attrs.query, attrs.anchor)].filter(Boolean).join(" ");
    if (where) said.push(where);
  }
  if (show === "address" && attrs.title) said.push(t("diff.linkTitle", { title: attrs.title }));
  const goes = said.length > 0;
  if (show === "address" && attrs.newTab === true) said.push(t("diff.newTab"));
  if (said.length === 0) return null;
  return (
    <>
      {" "}
      <span className="link-note" data-testid="link-note">
        {goes ? <span className="visually-hidden">{t("diff.goesTo")} </span> : null}({said.join(", ")})
      </span>
    </>
  );
}

const Notes = createContext<{ runs: ReadonlyMap<Mark, LinkRun>; titles: EntryTitles | undefined; show: "address" | "host" }>({ runs: new Map(), titles: undefined, show: "address" });

/** One set for every document, so a link keeps its element (and the focus on it) while an answer is being written. */
const MARKS: RichTextMarks = {
  link: function LinkWithNote({ mark, children }) {
    const { runs, titles, show } = useContext(Notes);
    const run = runs.get(mark);
    return (
      <>
        <ReviewLink mark={mark}>{children}</ReviewLink>
        {run ? <LinkNote run={run} titles={titles} show={show} /> : null}
      </>
    );
  },
};

/** A document with where its links go beside them. */
export function ReviewText({ value, titles, show = "address" }: { value: RichTextValue; titles?: EntryTitles | undefined; show?: "address" | "host" }) {
  const { doc, runs } = useMemo(() => withLinkRuns(value), [value]);
  const notes = useMemo(() => ({ runs, titles, show }), [runs, titles, show]);
  return (
    <Notes.Provider value={notes}>
      <RichText value={doc} marks={MARKS} />
    </Notes.Provider>
  );
}
