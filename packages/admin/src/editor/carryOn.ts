// A form that goes on in another layer (docs/spec/13-admin.md#saving). Its changeset closed: published, scheduled or discarded,
// or the entry taken out of it. Or the entry is in another layer now, as it moved into a changeset when somebody asked for
// approval of it. What isn't saved goes along, in the same form, and is in this browser until it is saved.
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { useApp, useWorkingIn } from "../app.js";
import { WRITABLE, useReadChangeset, useWorkingChangeset } from "../components/WorkingIn.js";
import { useI18n } from "../i18n/i18n.js";
import { dropText, keepText, readText, type CameFrom, type ClosedBy } from "../model/keptText.js";
import { isTransient, whereIs, type Layer } from "../model/onlyIn.js";
import { changesetTitle, sameId, takesEntry } from "../model/review.js";
import type { Carried } from "./EditorNotices.js";
import type { FormSaving } from "./saving.js";
import { CLOSED_REASONS, type EditorSession, type EditorTarget, type Entry } from "./session.js";

/** How long to wait before each new try at a read that didn't arrive. */
const TRY_AGAIN_MS = [500, 1000, 2000, 4000, 8000];

/** Reads what a form can't go on without: again where it didn't arrive, while it is `wanted`. Null: it can't be read. */
export async function readAgain<T>(read: () => Promise<T>, wanted: () => boolean): Promise<T | null> {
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

/** Whether what the site shows of the entry was published by this changeset. (A published changeset no longer names what it had.) */
async function publishedBy(api: AuthoringClient, { entry, locale }: { entry: string; locale: string | null }, changeset: string): Promise<boolean> {
  try {
    const { items } = await api.call("entries.versions", { entry, kind: "published", limit: 20 });
    return items.some((v) => sameId(v.changeset, changeset) && (v.locale === null || v.locale === locale));
  } catch {
    return false;
  }
}

/** How often a changeset that is being published is asked for until it is: the shared draft has its text only then. */
const PUBLISHING_MS = 1000;

async function cameFrom(api: AuthoringClient, i18n: Parameters<typeof changesetTitle>[1], id: string, reason: string, wanted: () => boolean): Promise<CameFrom> {
  const otherwise: ClosedBy = reason === "changesetSent" ? "sent" : "closed";
  try {
    let changeset = await api.call("changesets.get", { changeset: id });
    while (changeset.state === "publishing" && wanted()) {
      await new Promise((resolve) => setTimeout(resolve, PUBLISHING_MS));
      changeset = await api.call("changesets.get", { changeset: id });
    }
    return { id, title: changesetTitle(changeset, i18n), by: reason === "takenOut" ? "takenOut" : (CLOSED_BY[changeset.state] ?? otherwise) };
  } catch {
    return { id, title: null, by: reason === "takenOut" ? "takenOut" : otherwise };
  }
}

/**
 * Moves the open form to the shared draft when a write is refused because its changeset takes no more of the entry's edits,
 * and to the layer that has the entry when its own has nothing of it any more. It tells the page (`onCarried`). Where the
 * entry can't be read there, the text stays held, and the alert or the notice says why. While `leaving` (the router is on
 * its way to another page, whose script loads first), it carries nothing anywhere.
 */
export function useCarryOn(saving: FormSaving, session: EditorSession, target: EditorTarget, initial: Entry, handing: boolean, leaving: boolean, onCarried: (now: Entry, to: Layer) => void): { carried: Carried | null; carrying: boolean; dismiss: () => void } {
  const { api } = useApp();
  const i18n = useI18n();
  const queries = useQueryClient();
  const { noteClosed, settle, chosen, stepOut, left, dismissLeft } = useWorkingIn();
  const readChangeset = useReadChangeset();
  const [carried, setCarried] = useState<Carried | null>(null);
  const [stays, setStays] = useState(false);
  const [from, setFrom] = useState<CameFrom | null>(null);
  const { entry, locale, changeset } = target;
  const { me } = session;
  const here = useRef(true);
  useEffect(() => {
    here.current = true;
    return () => {
      here.current = false;
    };
  }, []);
  // The page may start being left while an effect waits: the latest `leaving` tells it to stop.
  const leavingNow = useRef(leaving);
  leavingNow.current = leaving;

  // Kept over a reload.
  useEffect(() => {
    // What waits for a changeset that couldn't be read, or that the entry moved into, is for that one, or for the shared draft.
    const kept = readText(me, entry, locale);
    if (kept === null || (changeset !== null && !((kept.from.by === "unread" || kept.from.by === "moved") && sameId(kept.from.id, changeset)))) return;
    session.takeUp(kept.changes, initial);
    setFrom(kept.from);
    if (changeset !== null) return;
    const fresh = initial.sys.status !== "changed";
    setCarried({ from: kept.from, fresh });
    // It couldn't be read then: what happened to it, and its name, may be known now.
    if (kept.from.by === "unread")
      void cameFrom(api, i18n, kept.from.id, "changesetSent", () => here.current).then((came) => {
        if (here.current && came.title !== null) setCarried({ from: came, fresh });
      });
    // Once, as the form opens.
  }, []);

  const reasonOf = (s: EditorSession) => s.heldAt().find((h) => CLOSED_REASONS.includes(h.refusal.reason))?.refusal.reason ?? null;
  const own = changeset === null ? null : reasonOf(session);
  const pictures = changeset === null ? null : (saving.pictureForms.map((p) => reasonOf(p.session)).find((r) => r !== null) ?? null);
  // A picture taken out of the changeset takes only its own text along: the entry is still in it.
  const reason = own ?? (pictures === "changesetNotOpen" ? pictures : null);
  const unread = changeset !== null && (session.unread || saving.pictureForms.some((p) => p.session.unread));
  useEffect(() => {
    if (unread && changeset !== null) setFrom((was) => was ?? { id: changeset, title: null, by: "unread" });
  }, [unread, changeset]);
  const readShared = useCallback(
    async (wanted: () => boolean) => {
      const read = await readAgain(() => api.call("entries.get", { entry, locale, changeset: null }), wanted);
      if (read === null) return null;
      // Where only a changeset has it, or that can't be asked, the text stays where it is.
      const at = await whereIs(api, { entry, locale, changeset: null }, read).catch(() => undefined);
      return at === null ? read : null;
    },
    [api, entry, locale],
  );
  useEffect(() => {
    if (reason === null || changeset === null || leaving) return;
    let wanted = true;
    void (async () => {
      setFrom({ id: changeset, title: null, by: "closed" });
      const came = await cameFrom(api, i18n, changeset, reason, () => wanted);
      if (!wanted) return;
      setFrom(came);
      const now = await readShared(() => wanted);
      if (!wanted) return;
      if (now === null) {
        setStays(true);
        noteClosed(changeset);
      } else {
        // (The refusal goes as the text moves, and this effect with it: what follows still has to happen.)
        await session.moveTo(null, now);
        if (leavingNow.current || !here.current) return;
        setCarried({ from: came, fresh: now.sys.status !== "changed" });
        onCarried(now, null);
        await saving.movePictures();
        void saving.flush();
      }
      void queries.invalidateQueries({ queryKey: ["changeset", changeset] });
    })();
    return () => {
      wanted = false;
    };
    // The words are those of the language the form opened in.
  }, [reason, changeset, leaving, readShared, api, saving, queries, noteClosed, onCarried]);
  // Another layer has the entry now: the form goes on there, with what isn't saved.
  const { foundIn } = session;
  useEffect(() => {
    if (foundIn === null || leaving) return;
    const to = foundIn.changeset;
    let wanted = true;
    void (async () => {
      let came: CameFrom = { id: changeset ?? "", title: null, by: "movedOut" };
      if (to !== null) {
        const record = await readAgain(() => readChangeset(to), () => wanted);
        if (!wanted) return;
        if (record === null) {
          came = { id: to, title: null, by: "movedAway" };
          setFrom(came);
          setCarried({ from: came, fresh: false });
          return;
        }
        came = { id: to, title: changesetTitle(record, i18n), by: "moved" };
      }
      const now = await readAgain(() => api.call("entries.get", { entry, locale, changeset: to }), () => wanted);
      // (One that didn't arrive is tried again as the form reads its draft again.)
      if (!wanted || now === null) return;
      setFrom(came);
      await session.moveTo(to, now);
      if (leavingNow.current || !here.current) return;
      setCarried({ from: came, fresh: false });
      onCarried(now, to);
      void saving.flush();
    })();
    return () => {
      wanted = false;
    };
  }, [foundIn, leaving, session, saving, api, readChangeset, onCarried]);
  const strays = saving.pictureForms.some((p) => p.session.foundIn !== null);
  useEffect(() => {
    if (strays && !leaving) void saving.followPictures();
  }, [strays, leaving, saving]);
  // One message about a changeset: the form's, which says where the last words are.
  const twice = carried !== null && left !== null && sameId(carried.from.id, left.id);
  useEffect(() => {
    if (twice) dismissLeft();
  }, [twice, dismissLeft]);
  // The changeset was sent for approval while this entry, which it doesn't have, is open in it: the form goes on in the
  // shared draft too. What isn't saved goes along by the check before the first write. (One that takes no more edits gets the alert.)
  const { data: working } = useWorkingChangeset();
  const sent = changeset !== null && foundIn === null && working !== undefined && sameId(working.id, changeset) && WRITABLE.includes(working.state) && !takesEntry(working, entry, chosen.current) ? working : null;
  useEffect(() => {
    if (sent === null || reason !== null || leaving || session.joined) return;
    if (session.dirty) return void session.flush();
    let wanted = true;
    void (async () => {
      const now = await readShared(() => wanted);
      if (!wanted || now === null || session.target.changeset === null) return;
      const typed = session.unsaved;
      await session.moveTo(null, now);
      if (leavingNow.current || !here.current) return;
      onCarried(now, null);
      if (typed) setCarried({ from: { id: sent.id, title: changesetTitle(sent, i18n), by: "sent" }, fresh: now.sys.status !== "changed" });
      else stepOut(sent);
      await saving.movePictures();
    })();
    return () => {
      wanted = false;
    };
  }, [sent, reason, leaving, session, saving, readShared, onCarried, stepOut]);
  // Its changeset was published: the form goes back to the shared draft by itself, and says that the entry is live. (`handing`:
  // the person published it here, and another form comes.) Words that wait for a choice go along, as when a write was refused.
  const [unmoved, setUnmoved] = useState(false);
  const out = !handing && !leaving && !unmoved && changeset !== null && foundIn === null && reason === null && working !== undefined && sameId(working.id, changeset) && (working.state === "published" || working.state === "publishing") ? working : null;
  const leaves = out === null ? null : changeset;
  useLayoutEffect(() => {
    if (leaves === null) return;
    settle(leaves);
    return () => settle(null);
  }, [leaves, settle]);
  const unsent = saving.dirty;
  useEffect(() => {
    if (out === null) return;
    if (out.state === "publishing") {
      const timer = setInterval(() => void readChangeset(out.id).catch(() => undefined), PUBLISHING_MS);
      return () => clearInterval(timer);
    }
    // (Refused, it goes on as above. One that doesn't arrive is tried again, and then this goes on.)
    if (unsent) return void saving.flush();
    let wanted = true;
    void (async () => {
      const now = await readShared(() => wanted);
      if (!wanted) return;
      if (now === null) return setUnmoved(true);
      const typed = session.unsaved;
      const came: CameFrom = { id: out.id, title: changesetTitle(out, i18n), by: "published" };
      if (typed) setFrom(came);
      await session.moveTo(null, now);
      if (leavingNow.current || !here.current) return;
      const onSite = now.sys.publishedAt !== null && (now.sys.status === "published" || now.sys.status === "changed");
      const isLive = !typed && onSite && (await publishedBy(api, { entry, locale }, out.id));
      if (leavingNow.current || !here.current) return;
      if (typed) setCarried({ from: came, fresh: now.sys.status !== "changed" });
      else if (isLive) setCarried({ from: { id: out.id, title: now.sys.title, by: "live" }, fresh: false });
      onCarried(now, null);
      // One of the others in it, or taken off the site by it: only the changeset is said to be published.
      if (!typed && !isLive) stepOut(out);
      await saving.movePictures();
      void queries.invalidateQueries({ queryKey: ["changeset", out.id] });
    })();
    return () => {
      wanted = false;
    };
  }, [out?.id, out?.state, unsent, session, saving, readShared, readChangeset, onCarried, stepOut]);
  useEffect(() => {
    if (leaving || own !== null || changeset === null || (pictures !== "takenOut" && pictures !== "changesetSent")) return;
    let wanted = true;
    void saving.movePictures("takenOut", "changesetSent");
    if (pictures !== "takenOut") {
      void cameFrom(api, i18n, changeset, pictures, () => wanted).then((came) => {
        if (wanted && !leavingNow.current && here.current) setCarried({ from: { ...came, by: "picture" }, fresh: false });
      });
    }
    return () => {
      wanted = false;
    };
  }, [pictures, own, leaving, saving, api, changeset, i18n]);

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

  return { carried, carrying: (reason !== null && !stays) || foundIn !== null, dismiss: useCallback(() => setCarried(null), []) };
}
