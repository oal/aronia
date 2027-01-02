// The comments of the page on the stage (docs/spec/15-comments.md#in-the-admin): tells the page which to mark, hears what the person selects and
// presses there, and draws over the frame the button that starts a comment, the composer and the thread. It stands beside the
// editor's page, not in an entry's form, so the thread and its focus go along from one entry to the next.
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { stageBottom } from "../components/frame.js";
import { Icon } from "../components/icons.js";
import { initials } from "../components/PersonMenu.js";
import { MAX_COMMENT_MARKS, type PreviewChannel, type RegionRect } from "../editor/preview/link.js";
import { useMediaQuery } from "../editor/preview/layout.js";
import type { EditorMode } from "../editor/search.js";
import { inWindow } from "../editor/surface/FieldPopover.js";
import { useI18n } from "../i18n/i18n.js";
import { actorName } from "../model/review.js";
import { CommentPopover } from "./CommentPopover.js";
import { useComments } from "./CommentsProvider.js";
import { commentKeys } from "./CommentsTab.js";
import { CommentAbsent, CommentComposer, CommentThread } from "./CommentThread.js";
import { DRAFT_ID, draftKey, draftMark, markOf, onceEach } from "./model.js";

/** AltGr writes a letter, and Windows reports it as Ctrl and Alt. Option on a Mac does too: there Cmd says it is a shortcut. */
const writesLetter = (event: KeyboardEvent) => !event.metaKey && event.getModifierState("AltGraph");
/** How long a press on marked words waits for a second one, which edits the text instead. */
const SECOND_PRESS_MS = 300;

export function PageComments({ channel, mode, page, away }: { channel: PreviewChannel; mode: EditorMode; /** The entry's page has the stage. */ page: boolean; /** The person walked to a page that is no entry's. */ away: boolean }) {
  const i18n = useI18n();
  const { t, lang } = i18n;
  const comments = useComments();
  const phone = useMediaQuery("(max-width: 820px)");
  // Counts the page's loads: what the overlay can do is known after each.
  const [loads, setLoads] = useState(0);
  const [at, setAt] = useState<{ id: string; rect: RegionRect } | null>(null);
  const takes = page && !away && loads > 0 && channel.has("comments");
  const browsing = page && !away && mode === "browse";
  const chosen = comments?.draft ? DRAFT_ID : (comments?.chosen ?? null);

  const latest = useRef({ comments, browsing, takes });
  latest.current = { comments, browsing, takes };
  useEffect(() => {
    let second: number | undefined;
    const stop = channel.hear((said) => {
      const { comments: now, browsing: on } = latest.current;
      if (now === null) return;
      if (said.kind === "loaded") {
        setLoads((n) => n + 1);
        setAt(null);
        now.setSelection(null);
      } else if (said.kind === "marks") {
        if (!latest.current.takes) return;
        now.setFound(said.found.filter((id) => id !== DRAFT_ID), said.entries);
        setAt(said.chosen);
      } else if (said.kind === "selection" && said.selection === null && !said.write) now.setSelection(null);
      else if (!on) return;
      else if (said.kind === "selection") {
        window.clearTimeout(second);
        if (said.write && now.mayWrite) now.begin(said.selection);
        // Dismissed here, while the page has them selected still: only the person's own act there offers it again.
        else if (!said.write && (now.selection !== null || document.activeElement === channel.element)) now.setSelection(now.mayWrite ? said.selection : null);
      } else {
        window.clearTimeout(second);
        const { id, marker } = said;
        if (id === null) {
          if (now.draft === null || now.typed(draftKey(now.draft)) === "") now.close();
        } else if (marker) now.choose(id);
        else second = window.setTimeout(() => latest.current.comments?.choose(id), SECOND_PRESS_MS);
      }
    });
    return () => {
      window.clearTimeout(second);
      stop();
    };
  }, [channel]);

  // Nothing is selected on a page that isn't browsed: it says so again when something is.
  const setSelection = comments?.setSelection;
  useEffect(() => {
    if (!browsing) setSelection?.(null);
  }, [browsing, setSelection]);

  // How large the stage draws the page: its markers keep their size.
  const [scale, setScale] = useState(1);
  useEffect(() => {
    const frame = channel.element;
    if (!takes || frame === null) return;
    const measure = () => {
      const width = frame.getBoundingClientRect().width;
      // In steps, so dragging the window's edge doesn't send one set after another.
      if (frame.offsetWidth > 0 && width > 0) setScale(Math.min(1, Math.round((width / frame.offsetWidth) * 20) / 20));
    };
    measure();
    const sizes = typeof ResizeObserver === "function" ? new ResizeObserver(measure) : null;
    sizes?.observe(frame);
    const stage = frame.closest(".editor-stage");
    if (stage) sizes?.observe(stage);
    return () => sizes?.disconnect();
  }, [channel, takes, loads]);

  const gone = comments?.gone ?? false;
  const open = gone ? null : (comments?.comment ?? null);
  const all = useMemo(() => {
    if (!comments || !browsing) return null;
    // The open one is marked whatever became of it: its thread stands at the words.
    const shown = onceEach(open === null || !comments.shows(open) ? [] : [open], comments.marks ? comments.markable : []);
    return {
      marks: [
        ...(comments.draft ? [draftMark(comments.draft)] : []),
        ...shown.slice(0, MAX_COMMENT_MARKS - 1).map((c) => {
          const who = actorName(c.author, { t });
          const many = (c.replies?.length ?? 0) + 1;
          const label = c.fixedIn ? t("comments.fixed") : initials(who);
          return markOf(c, many > 1 ? `${label} · ${many}` : label, t("comments.marker", { who }));
        }),
      ],
      chosen: gone ? null : chosen,
      select: comments.mayWrite,
      scale,
      messages: { comment: t("comments.write"), list: t("comments.tab") },
    };
    // The language's words come with `lang`.
  }, [comments?.markable, comments?.shows, comments?.marks, comments?.draft, comments?.mayWrite, open, gone, chosen, browsing, scale, lang]);
  useEffect(() => channel.comments(all), [channel, all]);
  useEffect(() => () => channel.comments(null), [channel]);

  // What a page shows is forgotten with it: another entry's comments are none of this one's.
  const setFound = comments?.setFound;
  useEffect(() => {
    if (takes) return () => setFound?.([], []);
  }, [setFound, takes]);

  const setOnStage = comments?.setOnStage;
  useEffect(() => {
    setOnStage?.({ mode, marks: takes });
    return () => setOnStage?.(null);
  }, [setOnStage, mode, takes]);

  // The keys work from the admin too: what is selected on the page stays selected there.
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      const { comments: now, browsing: on } = latest.current;
      if (!(event.ctrlKey || event.metaKey) || !event.altKey || event.shiftKey || writesLetter(event) || event.code !== "KeyM" || !on || !now?.mayWrite || event.defaultPrevented) return;
      event.preventDefault();
      now.begin(now.selection);
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, []);

  if (comments === null) return null;
  const { draft, walk, opened } = comments;
  const place = { of: chosen ?? "", frame: channel.element, rect: page && at !== null && at.id === chosen ? at.rect : null, waits: browsing && (loads === 0 || channel.has("comments")) };
  const draftClose = () => draft === null || comments.typed(draftKey(draft)) === "";
  const leave = () => {
    // A deleted comment takes no answer any more.
    if (gone && chosen !== null) comments.type(chosen, "");
    comments.close();
  };
  return (
    <>
      {comments.selection !== null && !comments.joined && browsing && draft === null ? <CommentHere channel={channel} overBar={phone} /> : null}
      {draft !== null ? (
        <CommentPopover title={t("comments.new")} place={place} opened={opened} onStep={null} onClose={comments.close} closes={draftClose}>
          <CommentComposer key={draftKey(draft)} draft={draft} hasPage={page} />
        </CommentPopover>
      ) : chosen !== null ? (
        <CommentPopover
          title={walk.at < 0 ? t("comments.thread") : t(walk.scope === "site" ? "comments.at.site" : "comments.at.page", { at: walk.at + 1, count: walk.count })}
          {...(walk.at < 0 ? {} : { hiddenTitle: t("comments.thread") })}
          place={place}
          opened={opened}
          onStep={walk.comments.length > (walk.at < 0 ? 0 : 1) ? comments.step : null}
          onClose={leave}
          closes={() => !gone || comments.typed(chosen) === ""}
        >
          {open !== null ? <CommentThread key={open.id} comment={open} marked={place.rect !== null} /> : <CommentAbsent id={chosen} />}
        </CommentPopover>
      ) : null}
    </>
  );
}

const GAP = 8;
const EDGE = 8;

/** "Comment", beside what is selected on the page; on a phone over the bar, as the browser's own menu stands at the selection. */
function CommentHere({ channel, overBar }: { channel: PreviewChannel; overBar: boolean }) {
  const { t } = useI18n();
  const comments = useComments()!;
  const button = useRef<HTMLButtonElement>(null);
  const { selection, begin, setSelection } = comments;
  const keys = commentKeys();
  const put = useCallback(() => {
    const el = button.current;
    if (el === null || selection === null) return;
    const words = inWindow(channel.element, selection.rect);
    const stage = channel.element?.closest(".editor-stage")?.getBoundingClientRect();
    const [left, right, top, bottom] = [stage?.left ?? 0, stage?.right ?? window.innerWidth, stage?.top ?? 0, stageBottom()];
    const middle = overBar ? (left + right) / 2 : (words.left + words.right) / 2;
    const above = words.top - GAP - el.offsetHeight;
    const y = overBar ? bottom - 12 - el.offsetHeight : above >= top + EDGE ? above : Math.min(words.bottom + GAP, bottom - EDGE - el.offsetHeight);
    el.style.setProperty("left", `${Math.round(Math.max(left + EDGE, Math.min(middle - el.offsetWidth / 2, right - EDGE - el.offsetWidth)))}px`);
    el.style.setProperty("top", `${Math.round(y)}px`);
  }, [channel, selection, overBar]);
  useLayoutEffect(put, [put]);
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.key === "Escape") setSelection(null);
    };
    document.addEventListener("keydown", onKey);
    window.addEventListener("resize", put);
    return () => {
      document.removeEventListener("keydown", onKey);
      window.removeEventListener("resize", put);
    };
  }, [setSelection, put]);
  return (
    <button ref={button} type="button" className="comment-here" aria-keyshortcuts={keys.aria} title={t("comments.write.hint", { keys: keys.shown })} onMouseDown={(e) => e.preventDefault()} onClick={() => begin(selection)} data-testid="comment-here">
      <Icon name="comment" />
      {t("comments.write")}
    </button>
  );
}
