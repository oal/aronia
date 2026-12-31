// What the page says after the publish dialog did something: that it is live, or which changeset it went into and where
// to find it.
import { useCallback, useRef, useState } from "react";
import { useNavigate } from "@tanstack/react-router";
import type { ToastMessage } from "../../components/Toast.js";
import { useI18n } from "../../i18n/i18n.js";
import type { Released } from "../PublishEntry.js";

export function useReleasedToast(): { message: ToastMessage | null; say: (released: Released) => void; /** Says something else that was done. */ tell: (text: string) => void; close: () => void } {
  const { t } = useI18n();
  const navigate = useNavigate();
  const [message, setMessage] = useState<ToastMessage | null>(null);
  const messages = useRef(0);
  const close = useCallback(() => setMessage(null), []);
  const say = (released: Released) => {
    const id = ++messages.current;
    if (released.kind === "published") {
      const live = t(released.pages ? "publish.toast.pages" : "publish.toast.entries", { count: released.live });
      const text = released.live === 0 ? t("publish.toast.none") : released.ends ? `${live} ${t("end.done.set", released.ends)}` : live;
      setMessage({ id, text, link: released.page ? { label: t("site.see"), href: released.page } : undefined });
      return;
    }
    const { changeset } = released;
    const text =
      released.kind === "asked"
        ? t("publish.toast.asked", { title: changeset.title })
        : released.kind === "scheduled"
          ? t("publish.toast.scheduled", { title: changeset.title, when: released.when })
          : t(released.unsure ? "publish.toast.unsure" : "publish.toast.moved", { title: changeset.title });
    const open = () => {
      close();
      void navigate({ to: "/changesets/$id", params: { id: changeset.id }, search: {} });
    };
    setMessage({ id, text, action: { label: t("publish.toast.open"), run: open } });
  };
  const tell = (text: string) => setMessage({ id: ++messages.current, text });
  return { message, say, tell, close };
}
