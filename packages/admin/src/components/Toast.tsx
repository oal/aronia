// A message about what was just done, with a way back: at the foot of the page until it is closed or the next takes its
// place. It never goes by itself, since undoing would then be a race.
import { useEffect, useLayoutEffect, useRef, type RefObject } from "react";
import { useI18n } from "../i18n/i18n.js";
import { Button } from "./ui.js";

export interface ToastMessage {
  /** Another for each message, so the same words said again are announced again. */
  id: number;
  text: string;
  action?: { label: string; run: () => void } | undefined;
  /** An address of the site's, which opens in a tab of its own. */
  link?: { label: string; href: string } | undefined;
}

/** What stands right over the bar: the toast goes above it, so it never covers what the person must know. */
const NOTES = ".stage-notes, .editor-strip, .editor-tools";
/** What gets smaller as a note comes that wasn't there: the notes are looked for again then. */
const GIVES_ROOM = ".editor-stage";

function useAboveNotes(place: RefObject<HTMLDivElement | null>, shown: boolean): void {
  useLayoutEffect(() => {
    if (!shown || typeof ResizeObserver !== "function") return;
    // Told also when one is taken off the page, as when the form is replaced: what stands there instead is measured then.
    const sizes = new ResizeObserver(() => measure());
    const seen = new Set<Element>();
    const measure = () => {
      const notes = [...document.querySelectorAll<HTMLElement>(NOTES)];
      const watched = [...notes, ...document.querySelectorAll(GIVES_ROOM)];
      for (const el of watched) if (!seen.has(el)) sizes.observe(el);
      for (const gone of seen) if (!gone.isConnected) sizes.unobserve(gone);
      seen.clear();
      for (const el of watched) seen.add(el);
      place.current?.style.setProperty("--over-notes", `${notes.reduce((sum, note) => sum + note.offsetHeight, 0)}px`);
    };
    measure();
    return () => sizes.disconnect();
  }, [place, shown]);
}

export function Toast({ message, onClose }: { message: ToastMessage | null; onClose: () => void }) {
  const { t } = useI18n();
  const action = useRef<HTMLButtonElement>(null);
  const place = useRef<HTMLDivElement>(null);
  useAboveNotes(place, message !== null);
  const id = message?.id;
  // What was pressed is gone with its row, so the keyboard goes on from here.
  useEffect(() => {
    if (id !== undefined && (document.activeElement === null || document.activeElement === document.body)) action.current?.focus();
  }, [id]);
  return (
    <div ref={place} className="toast-place" role="status">
      {message ? (
        <div key={message.id} className="toast" data-testid="toast">
          <span className="toast-text">{message.text}</span>
          {message.action ? (
            <Button ref={action} size="sm" onPress={message.action.run}>
              {message.action.label}
            </Button>
          ) : null}
          {message.link ? (
            <a className="button button-secondary button-sm" href={message.link.href} target="_blank" rel="noreferrer" data-testid="toast-link">
              {message.link.label}
            </a>
          ) : null}
          <Button size="sm" variant="quiet" icon="close" aria-label={t("common.close")} onPress={onClose} />
        </div>
      ) : null}
    </div>
  );
}
