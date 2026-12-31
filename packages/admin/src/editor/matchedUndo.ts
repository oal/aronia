// The Undo offered after a matched-list removal, shared by the entry editor and the form the picker creates. The
// session tracks the removal and what the core named for the other languages' texts; the toast only asks it to undo.
import { useCallback, useEffect, useRef } from "react";
import type { ToastMessage } from "../components/Toast.js";
import { useI18n } from "../i18n/i18n.js";
import { useReleasedToast } from "./publish/released.js";
import type { EditorSession } from "./session.js";

export interface MatchedRemovalUndo {
  message: ToastMessage | null;
  onClose: () => void;
  onMatchedRemoved: (name: string) => void;
}

export function useMatchedRemovalUndo(session: EditorSession): MatchedRemovalUndo {
  const i18n = useI18n();
  const { t } = i18n;
  const toast = useReleasedToast();
  const latest = useRef({ toast, i18n });
  latest.current = { toast, i18n };
  const token = useRef(0);
  useEffect(
    () =>
      session.onRemovalChange(() => {
        if (token.current !== 0 && session.currentRemovalId !== token.current) {
          token.current = 0;
          latest.current.toast.close();
        }
      }),
    [session],
  );
  const onMatchedRemoved = useCallback(
    (name: string) => {
      const id = session.currentRemovalId;
      token.current = id;
      latest.current.toast.undo(t("editor.list.removed", { name }), t("editor.list.undo"), () => {
        void session.undoRemoval().then((outcome) => {
          // Another item was removed meanwhile: the toast is about that one now.
          if (token.current !== 0 && token.current !== id) return;
          if (!outcome.ok) {
            latest.current.toast.warn(latest.current.i18n.t("matched.undoFailed"));
            return;
          }
          if (outcome.missing.length > 0) {
            const languages = latest.current.i18n.list(outcome.missing.map((locale) => latest.current.i18n.languageName(locale)));
            latest.current.toast.tell(latest.current.i18n.t("matched.undoNotRestored", { languages }));
            return;
          }
          token.current = 0;
          latest.current.toast.close();
        });
      });
    },
    [session, t],
  );
  const onClose = useCallback(() => {
    token.current = 0;
    session.endRemoval();
    latest.current.toast.close();
  }, [session]);
  return { message: toast.message, onClose, onMatchedRemoved };
}
