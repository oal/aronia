// A changeset that closes under an open form (docs/spec/13-admin.md#saving): published, scheduled or discarded, or the entry
// taken out of it. What isn't saved goes on in the shared draft, in the same form, and is in this browser until it is saved.
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useRef, useState } from "react";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { useApp, useWorkingIn } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { dropText, keepText, readText, type CameFrom, type ClosedBy } from "../model/keptText.js";
import { changesetTitle } from "../model/review.js";
import type { Carried } from "./EditorNotices.js";
import type { FormSaving } from "./saving.js";
import { CLOSED_REASONS, isTransient, type EditorSession, type EditorTarget, type Entry } from "./session.js";

/** How long to wait before each new try at a read that didn't arrive. */
const TRY_AGAIN_MS = [500, 1000, 2000, 4000, 8000];

/** Reads what a form can't go on without: again where it didn't arrive, while it is `wanted`. Null: it can't be read. */
export async function readAgain(read: () => Promise<Entry>, wanted: () => boolean): Promise<Entry | null> {
  for (const wait of [...TRY_AGAIN_MS, null]) {
    try {
      return await read();
    } catch (error) {
      if (wait === null || !isTransient(error)) return null;
      await new Promise((resolve) => setTimeout(resolve, wait));
      if (!wanted()) return null;
    }
  }
  return null;
}

const CLOSED_BY: { readonly [state: string]: ClosedBy | undefined } = { published: "published", publishing: "published", scheduled: "scheduled", failed: "scheduled", abandoned: "abandoned" };

/** How often a changeset that is being published is asked for until it is: the shared draft has its text only then. */
const PUBLISHING_MS = 1000;

async function cameFrom(api: AuthoringClient, i18n: Parameters<typeof changesetTitle>[1], id: string, takenOut: boolean, wanted: () => boolean): Promise<CameFrom> {
  try {
    let changeset = await api.call("changesets.get", { changeset: id });
    while (changeset.state === "publishing" && wanted()) {
      await new Promise((resolve) => setTimeout(resolve, PUBLISHING_MS));
      changeset = await api.call("changesets.get", { changeset: id });
    }
    return { id, title: changesetTitle(changeset, i18n), by: takenOut ? "takenOut" : (CLOSED_BY[changeset.state] ?? "closed") };
  } catch {
    return { id, title: null, by: takenOut ? "takenOut" : "closed" };
  }
}

/**
 * Moves the open form to the shared draft when a write is refused because its changeset takes no more of the entry's edits,
 * and tells the page (`onCarried`). Where the entry can't be read there, the text stays held and the alert says it closed.
 */
export function useCarryOn(saving: FormSaving, session: EditorSession, target: EditorTarget, initial: Entry, onCarried: (now: Entry) => void): { carried: Carried | null; carrying: boolean; dismiss: () => void } {
  const { api } = useApp();
  const i18n = useI18n();
  const queries = useQueryClient();
  const { noteClosed } = useWorkingIn();
  const [carried, setCarried] = useState<Carried | null>(null);
  const [stays, setStays] = useState(false);
  const [from, setFrom] = useState<CameFrom | null>(null);
  const { entry, locale, changeset } = target;
  const { me } = session;

  // Kept over a reload.
  useEffect(() => {
    const kept = changeset === null ? readText(me, entry, locale) : null;
    if (kept === null) return;
    session.takeUp(kept.changes, initial);
    setFrom(kept.from);
    setCarried({ from: kept.from, fresh: initial.sys.status !== "changed" });
    // Once, as the form opens.
  }, []);

  const reasonOf = (s: EditorSession) => s.heldAt().find((h) => CLOSED_REASONS.includes(h.refusal.reason))?.refusal.reason ?? null;
  const own = changeset === null ? null : reasonOf(session);
  const pictures = changeset === null ? null : (saving.pictureForms.map((p) => reasonOf(p.session)).find((r) => r !== null) ?? null);
  // A picture taken out of the changeset takes only its own text along: the entry is still in it.
  const reason = own ?? (pictures === "changesetNotOpen" ? pictures : null);
  const here = useRef(true);
  useEffect(() => {
    here.current = true;
    return () => {
      here.current = false;
    };
  }, []);
  useEffect(() => {
    if (reason === null || changeset === null) return;
    let wanted = true;
    void (async () => {
      setFrom({ id: changeset, title: null, by: "closed" });
      const came = await cameFrom(api, i18n, changeset, reason === "takenOut", () => wanted);
      if (!wanted) return;
      setFrom(came);
      const now = await readAgain(
        () => api.call("entries.get", { entry, locale, changeset: null }),
        () => wanted,
      );
      if (!wanted) return;
      if (now === null) {
        setStays(true);
        noteClosed(changeset);
      } else {
        // (The refusal goes as the text moves, and this effect with it: what follows still has to happen.)
        await session.moveTo(null, now);
        if (!here.current) return;
        setCarried({ from: came, fresh: now.sys.status !== "changed" });
        onCarried(now);
        await saving.movePictures();
        void saving.flush();
      }
      void queries.invalidateQueries({ queryKey: ["changeset", changeset] });
    })();
    return () => {
      wanted = false;
    };
    // The words are those of the language the form opened in.
  }, [reason, changeset, entry, locale, api, saving, queries, noteClosed, onCarried]);
  useEffect(() => {
    if (pictures === "takenOut" && own === null) void saving.movePictures("takenOut");
  }, [pictures, own, saving]);

  useEffect(() => {
    if (from === null) return;
    const keep = () => (session.unsaved ? keepText(me, entry, locale, { changes: session.buffer.unsavedChanges(), from }) : dropText(me, entry, locale));
    keep();
    const stop = session.subscribe(keep);
    return () => {
      stop();
      // The form closed: all of it is saved, or the person was asked and let it go.
      dropText(me, entry, locale);
    };
  }, [from, session, me, entry, locale]);

  return { carried, carrying: reason !== null && !stays, dismiss: useCallback(() => setCarried(null), []) };
}
