// What the page says after the publish dialog did something: that it is live, or which changeset it went into and where
// to find it.
import { useCallback, useRef, useState } from "react";
import { useNavigate } from "@tanstack/react-router";
import type { ToastMessage } from "../../components/Toast.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import type { Released } from "../PublishEntry.js";

type Published = Extract<Released, { kind: "published" }>;

/** What went live: the languages, where the person chose them, and the ones that are drafts still. */
function liveText({ live, pages, languages }: Published, { t, list, languageName }: Pick<I18n, "t" | "list" | "languageName">): string {
  const drafts = languages?.drafts ?? [];
  if (languages && live === 1) {
    const { published } = languages;
    const names = (locales: readonly string[]) => sentence(list(locales.map((l) => languageName(l, true))));
    return [published.length === 0 ? t("publish.toast.shared") : t("publish.toast.languages", { count: published.length, languages: names(published) }), ...(drafts.length > 0 ? [t("publish.toast.drafts", { count: drafts.length, languages: names(drafts) })] : [])].join(" ");
  }
  const text = t(pages ? "publish.toast.pages" : "publish.toast.entries", { count: live });
  return languages && drafts.length > 0 ? `${text} ${t("publish.toast.draftsOf", { title: languages.title, languages: list(drafts.map((l) => languageName(l, true))) })}` : text;
}

const sentence = (text: string) => text.charAt(0).toLocaleUpperCase() + text.slice(1);

export function useReleasedToast(): { message: ToastMessage | null; say: (released: Released) => void; /** Says something else that was done. */ tell: (text: string) => void; /** Says something failed, keeping the toast's action open to try again. */ warn: (text: string) => void; /** Says something that was done with an action to take it back. */ undo: (text: string, label: string, run: () => void) => void; close: () => void } {
  const i18n = useI18n();
  const { t } = i18n;
  const navigate = useNavigate();
  const [message, setMessage] = useState<ToastMessage | null>(null);
  const messages = useRef(0);
  const close = useCallback(() => setMessage(null), []);
  const say = (released: Released) => {
    const id = ++messages.current;
    if (released.kind === "published") {
      const live = liveText(released, i18n);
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
  const warn = (text: string) => setMessage((m) => (m === null ? null : { ...m, id: ++messages.current, text }));
  const undo = (text: string, label: string, run: () => void) => setMessage({ id: ++messages.current, text, action: { label, run } });
  return { message, say, tell, warn, undo, close };
}
