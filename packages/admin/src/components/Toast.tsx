// A message about what was just done, with a way back: at the foot of the page until it is closed or the next takes its
// place. It never goes by itself, since undoing would then be a race.
import { useEffect, useRef } from "react";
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

export function Toast({ message, onClose }: { message: ToastMessage | null; onClose: () => void }) {
  const { t } = useI18n();
  const action = useRef<HTMLButtonElement>(null);
  const id = message?.id;
  // What was pressed is gone with its row, so the keyboard goes on from here.
  useEffect(() => {
    if (id !== undefined && (document.activeElement === null || document.activeElement === document.body)) action.current?.focus();
  }, [id]);
  return (
    <div className="toast-place" role="status">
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
