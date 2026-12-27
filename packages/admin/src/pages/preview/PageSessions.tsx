// The editor sessions of the pages edited on in the full-screen preview (docs/spec/13-admin.md#full-screen-m22-a), above
// the frame and outliving its pages. The page shown has one for its entry; a page left while something typed there isn't
// saved keeps its own (its text, its lease) until it is saved, discarded, or the person comes back to it, by whatever
// way: there is one session for an entry, locale and layer, never two (`partKey`). Leaving the preview, or closing the
// tab, asks about all of them, as the editor's form does (`useLeaveQuestion`); opening an entry's form hands its session
// to the editor instead (`handOver`), where what isn't saved is resolved. Since M23 a field of the page shown can be open
// over the page (`field`): its surface (`FieldSurface`) edits it on the same session. Holds no rule.
import { useBlocker } from "@tanstack/react-router";
import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode, type RefObject } from "react";
import { mayRun, useAccess, useAdminClient, useApp, useSessionInfo, useWorkingIn } from "../../app.js";
import { useAssistantLink } from "../../assistant/AssistantProvider.js";
import type { PointedSession } from "../../assistant/pointing.js";
import { useI18n } from "../../i18n/i18n.js";
import type { FormModel, TypeDef } from "../../model/form.js";
import { getAt, pathOf, same } from "../../model/patch.js";
import { rightsFor, writes } from "../../model/rights.js";
import { titleOf } from "../../model/title.js";
import { FINISHED_STATES } from "../../model/workingIn.js";
import { releaseLeaseOnExit } from "../../api.js";
import { handedOver, handOver, isWaiting, partKey, received } from "../../editor/handOver.js";
import { pathLabel, useLeaveQuestion, type OpenForm } from "../../editor/leave.js";
import { holderName, othersLeases, useLease } from "../../editor/lease.js";
import { EditorSession, REFRESH_MS, type Entry, type EditorTarget, type SaveState } from "../../editor/session.js";
import { sessionOptions, useFormValue } from "../../editor/useFormValue.js";
import type { PageEdit, PageFields, PreviewChannel } from "../../editor/preview/link.js";
import { usePageEdits } from "../../editor/preview/pageEdits.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import { FormContext } from "../../editor/context.js";
import { useSiteLocales } from "../../editor/locales.js";
import { fieldLabel } from "../../model/form.js";
import { placeField } from "./fieldPlace.js";
import { FieldSurface, type OpenField, type SurfaceControl } from "./FieldSurface.js";

/** Where a page is in the preview: what its address takes to come back to it. */
export interface PagePlace {
  site: string;
  path: string;
  locale: string | null;
}

/** The entry of the page shown, as the preview read it. */
export interface ShownPage {
  initial: Entry;
  type: TypeDef;
  model: FormModel;
  target: EditorTarget;
  place: PagePlace;
}

/** What a page's session tells the view: the fields the page may edit, its edits, and what the bar shows. */
export interface PageEditing {
  key: string;
  entry: string;
  target: EditorTarget;
  place: PagePlace;
  fields: PageFields;
  onEdit: (edit: PageEdit, active: boolean) => void;
  endEdit: () => void;
  title: string;
  editing: string | null;
  /** How its edits are saving, or null before the first. */
  state: SaveState | null;
  /** Who else is editing the part, so the page takes no edits; null when nobody is. */
  heldBy: string | null;
  /** The first place that waits for the person (refused, or changed by someone else too): its path and its name. */
  needs: { path: string; label: string } | null;
  /** The page was left, and what was typed there still isn't saved. */
  kept: boolean;
  retry: () => void;
  /** The name of what a region's path opens over the page (a field, a list item), or null where its form has nothing there. */
  nameOf: (path: string) => string | null;
  /** The entry's type, values and title as the session holds them now (a pointed chip's label), and its save before a turn. */
  read: () => PointedSession;
  /** The page's document loaded (it says it listens): the draft is read again, and what isn't saved is drawn on it. */
  loaded: () => void;
}

interface PageSessionsValue {
  /** The session of the page shown, once it is open. */
  page: PageEditing | null;
  /** The pages left with something not saved, in the order they were opened. */
  kept: readonly PageEditing[];
  /** Says which page is shown (null while none is known). */
  show: (page: ShownPage | null) => void;
  /** Drops what isn't saved on a page that was left. */
  discard: (key: string) => void;
  /** The next form opened is in the shared draft, whatever changeset the tab works in (the layer shown). */
  toShared: () => void;
  /** The field open over the page shown (M23), or null. */
  field: OpenField | null;
  /** Opens a field over the page shown, in place of the one open, or closes it (null). */
  setField: (field: Omit<OpenField, "key" | "switched"> | null) => void;
  /** Changes the open field as it is now (its region moved, it is widened), or closes it; nothing with none open. */
  changeField: (change: (open: OpenField) => OpenField | null) => void;
  /** The open field's surface, for what is pressed on the page. */
  surface: RefObject<SurfaceControl | null>;
}

const PageSessionsContext = createContext<PageSessionsValue | null>(null);

export function usePageSessions(): PageSessionsValue {
  const value = useContext(PageSessionsContext);
  if (value === null) throw new Error("The full-screen preview needs its PageSessions.");
  return value;
}

type Register = (key: string, form: (OpenForm & { target: EditorTarget }) | null) => void;

/** Keeps the sessions and the leave check around the preview (outside the part drawn anew for each layer). */
export function PageSessions({ channel, children, onEditor, onClosed }: { channel: PreviewChannel; children: ReactNode; onEditor: RefObject<((path: string) => void) | null>; onClosed: RefObject<((field: OpenField) => void) | null> }) {
  const [open, setOpen] = useState<readonly (ShownPage & { key: string })[]>([]);
  const [shown, setShown] = useState<string | null>(null);
  const shownRef = useRef(shown);
  const [views, setViews] = useState<ReadonlyMap<string, PageEditing>>(new Map());
  const forms = useRef(new Map<string, OpenForm & { target: EditorTarget }>());
  const register = useCallback<Register>((key, form) => {
    if (form) forms.current.set(key, form);
    else forms.current.delete(key);
  }, []);
  const show = useCallback((page: ShownPage | null) => {
    const key = page ? partKey(page.target) : null;
    shownRef.current = key;
    setShown(key);
    if (page === null || key === null) return;
    const next = { ...page, key };
    setOpen((pages) => (pages.some((p) => p.key === key) ? pages.map((p) => (p.key === key ? next : p)) : [...pages, next]));
  }, []);
  const onView = useCallback((key: string, view: PageEditing | null) => {
    setViews((before) => {
      const next = new Map(before);
      if (view) next.set(key, view);
      else next.delete(key);
      return next;
    });
  }, []);
  // A page left with everything saved (or come to be) closes, unless the person is back on it.
  const onSaved = useCallback((key: string) => {
    if (shownRef.current !== key) setOpen((pages) => pages.filter((p) => p.key !== key));
  }, []);
  const discard = useCallback((key: string) => {
    forms.current.get(key)?.session.abandon();
    setOpen((pages) => pages.filter((p) => p.key !== key));
  }, []);

  // Leaving the preview: every page's typing is written first. The entry whose form opens takes its own session along
  // (nothing of it is lost, so it isn't asked about); for the rest the person chooses, as in the editor.
  const { api } = useApp();
  const { changeset: workingIn, follow } = useWorkingIn();
  const shared = useRef(false);
  const leaving = useLeaveQuestion("leave");
  useBlocker({
    shouldBlockFn: async ({ next }) => {
      if (next.routeId === "/preview") return false;
      const toShared = shared.current;
      shared.current = false;
      const all = [...forms.current.values()];
      const search = next.search as { locale?: string; changeset?: string };
      const named = (form: { target: EditorTarget }) =>
        next.routeId === "/entries/$id" &&
        (next.params as { id?: string }).id === form.target.entry &&
        (search.changeset ?? null) === form.target.changeset &&
        (form.target.locale === null || search.locale === form.target.locale);
      await Promise.all(all.map((form) => form.session.flush()));
      // Its own form takes what isn't saved, if it opens there. Otherwise (the changeset was finished meanwhile, the
      // entry can't be read, the tab works in another changeset) it is asked about like the rest.
      const taking = all.find(named);
      const takes =
        taking === undefined || !taking.session.unsaved || ((taking.target.changeset !== null || toShared || workingIn === null) && (await formOpens(api, taking.target)));
      const opened = (form: { target: EditorTarget }) => takes && form === taking;
      const rest = all.filter((form) => !opened(form));
      if (!(await leaving.ask(rest))) return true;
      for (const form of all) {
        if (!form.session.unsaved) continue;
        if (opened(form)) handOver(form);
        else form.session.abandon();
      }
      if (toShared && workingIn !== null) follow(null);
      return false;
    },
    enableBeforeUnload: () => [...forms.current.values()].some((form) => form.session.unsaved),
  });
  const toShared = useCallback(() => {
    shared.current = true;
  }, []);

  const [opened, setOpened] = useState<OpenField | null>(null);
  const setField = useCallback((next: Omit<OpenField, "key" | "switched"> | null) => {
    setOpened((before) => (next === null || shownRef.current === null ? null : { ...next, key: shownRef.current, switched: before !== null }));
  }, []);
  const changeField = useCallback((change: (open: OpenField) => OpenField | null) => setOpened((before) => (before === null ? null : change(before))), []);
  // The page was left: its field closes with it (what was changed is in the draft).
  useEffect(() => setOpened((before) => (before !== null && before.key !== shown ? null : before)), [shown]);
  const field = opened !== null && opened.key === shown ? opened : null;
  const surface = useRef<SurfaceControl | null>(null);

  const page = shown !== null ? (views.get(shown) ?? null) : null;
  const value = useMemo((): PageSessionsValue => {
    const kept = open.flatMap((p) => {
      const view = p.key === shown ? undefined : views.get(p.key);
      return view?.kept ? [view] : [];
    });
    return { page, kept, show, discard, toShared, field, setField, changeField, surface };
  }, [open, shown, views, page, show, discard, toShared, field, setField, changeField]);
  return (
    <PageSessionsContext.Provider value={value}>
      {children}
      {open.map((p) => (
        <PageSession key={p.key} id={p.key} page={p} current={p.key === shown} channel={channel} register={register} onView={onView} onSaved={onSaved} onEditor={onEditor} onClosed={onClosed} />
      ))}
      {leaving.dialog}
    </PageSessionsContext.Provider>
  );
}

/**
 * Whether the editor can open an entry's form in this layer now: its script loads (it may be gone since an upgrade, and what is handed over is only
 * in this page's memory), the entry is read there, and its changeset isn't finished.
 */
async function formOpens(api: ReturnType<typeof useApp>["api"], target: EditorTarget): Promise<boolean> {
  try {
    const [changeset] = await Promise.all([
      target.changeset === null ? null : api.call("changesets.get", { changeset: target.changeset }),
      api.call("entries.get", { entry: target.entry, locale: target.locale, changeset: target.changeset }),
      import("../../editor/EntryEditor.js"),
    ]);
    return changeset === null || !FINISHED_STATES.includes(changeset.state);
  } catch {
    return false;
  }
}

/** A stable callback that always runs the latest `fn`. */
function useLatest<A extends unknown[]>(fn: (...args: A) => void): (...args: A) => void {
  const ref = useRef(fn);
  useLayoutEffect(() => {
    ref.current = fn;
  });
  return useCallback((...args: A) => ref.current(...args), []);
}

/**
 * A page's entry in an editor session without a form: it takes edits from the page through `set` and autosaves them
 * as patches, as the editor does (leases, history and conflicts the core's), and says what the bar shows. The lease is
 * taken once the person edits on the page (walking the site leases nothing) and kept until the session closes; someone
 * else's lease, no permission or grant limits leave the page with nothing to edit. The draft is read again as the form's
 * is, as the page loads and as an edit starts, so typing is based on what the page shows. Draws only the field open over
 * the page, if any.
 */
function PageSession({
  id,
  page: { initial, type, model, target, place },
  current,
  channel,
  register,
  onView,
  onSaved,
  onEditor,
  onClosed,
}: {
  id: string;
  page: ShownPage;
  current: boolean;
  channel: PreviewChannel;
  register: Register;
  onView: (key: string, view: PageEditing | null) => void;
  onSaved: (key: string) => void;
  onEditor: RefObject<((path: string) => void) | null>;
  onClosed: RefObject<((field: OpenField) => void) | null>;
}) {
  const { t } = useI18n();
  const { api, session: auth } = useApp();
  const access = useAccess();
  const me = useSessionInfo();
  const adminClient = useAdminClient();
  const [session] = useState(() => handedOver(target) ?? new EditorSession(api, target, initial, sessionOptions(model, type)));
  useSyncExternalStore(session.subscribe, session.getVersion, session.getVersion);
  useEffect(() => void received(session), [session]);
  // Back on the page, its entry was read again: an answer older than what the session has is ignored.
  useEffect(() => session.refreshed(initial), [session, initial]);
  const rights = rightsFor(access.data, session.sys.site, type.key, session.sys.rights);
  const canWrite = mayRun(access.data, "entries.update") && writes(rights);
  // Roles that don't count now may be why, and the frame's notice isn't here to say so.
  const lapsed = access.data?.signInAgain?.[0];
  const [edited, setEdited] = useState(() => session.unsaved);
  const release = useCallback((tgt: EditorTarget) => releaseLeaseOnExit(auth, tgt), [auth]);
  const lease = useLease(api, canWrite && edited ? target : null, release);
  const { forget } = lease;
  useEffect(() => {
    if (!edited) forget();
  }, [edited, forget]);
  // Someone else editing this part (their lease, as the entry was last read): the page takes no edits, as the form would be read-only.
  const others = othersLeases(session.sys.leases, target, me?.user.id ?? null, adminClient);
  const taken = lease.status === "other" || lease.status === "takenOver";
  const othersHold = edited ? taken : others.length > 0;
  const holder = edited ? lease.holder : (others[0] ?? null);
  const heldBy = canWrite && othersHold ? (holder ? holderName(holder, t, adminClient) : t("lease.someone")) : null;
  const readOnly = !canWrite || othersHold;
  useEffect(() => session.setReadOnly(readOnly), [session, readOnly]);
  useEffect(
    () => () => {
      // Handed over, it is the editor's from here.
      if (!isWaiting(session)) void session.flush().finally(() => session.dispose());
    },
    [session],
  );
  // Read again now and then, as an open form is; a save that didn't arrive is tried again, here and when the connection
  // comes back, so an edit kept past its page is saved without the person going back to it.
  useEffect(() => {
    const again = () => void (session.state === "unsaved" ? session.retry() : session.dirty ? undefined : session.reread());
    const timer = setInterval(() => {
      if (document.visibilityState !== "hidden") again();
    }, REFRESH_MS);
    const onHide = () => {
      if (document.visibilityState === "hidden") void session.flush();
    };
    const onOnline = () => {
      if (session.state === "unsaved") void session.retry();
    };
    document.addEventListener("visibilitychange", onHide);
    window.addEventListener("online", onOnline);
    return () => {
      clearInterval(timer);
      document.removeEventListener("visibilitychange", onHide);
      window.removeEventListener("online", onOnline);
    };
  }, [session]);

  // The page was left: written at once, and closed when everything is saved, now or later. Otherwise it is kept.
  const [kept, setKept] = useState(false);
  useEffect(() => {
    if (current) {
      setKept(false);
      return;
    }
    let left = true;
    void session.flush().then(() => {
      if (left) setKept(true);
    });
    return () => {
      left = false;
    };
  }, [session, current]);
  const unsaved = session.unsaved;
  useEffect(() => {
    if (kept && !unsaved) onSaved(id);
  }, [kept, unsaved, onSaved, id]);

  const pageLocale = type.localized ? target.locale : null;
  const { defaultLocale } = useSiteLocales(session.sys);
  const [said, setSaid] = useState("");
  const { field: openField, setField, changeField, surface } = usePageSessions();
  const field = current ? openField : null;
  const ctx = useFormValue({
    session,
    model,
    type,
    target,
    readOnly,
    sharedHint: target.locale !== null && defaultLocale !== null && target.locale !== defaultLocale,
    announce: setSaid,
    patchPage: (path, previous, value) => channel.patch({ entry: target.entry, locale: pageLocale, path, previous, value }),
    syncPage: (path, value) => channel.sync({ entry: target.entry, locale: pageLocale, path, value }),
  });
  const [editing, setEditing] = useState<string | null>(null);
  const { fields, onEdit, endEdit } = usePageEdits({
    session,
    model,
    type,
    target,
    readOnly,
    readOnlyFields: ctx.readOnlyFields,
    set: (path, value) => ctx.set(path, value),
    channel,
    onStart: (onPage) => {
      setEdited(true);
      setEditing(onPage.label);
      // One place at a time: the field open over the page gives way to the one edited in place (unless something typed
      // there isn't finished: it asks, and stays).
      if (surface.current?.mayLeave() ?? true) setField(null);
    },
    onEnd: () => setEditing(null),
  });

  // Text that isn't saved (refused, on its way, or not arrived) is still the page's draft here, but the site renders what
  // is saved: a page come back to (or loaded again) is patched to it, so the person sees, and edits on, what they typed.
  const drawUnsaved = useLatest(() => {
    for (const { path } of fields.editable) {
      const saved = getAt(session.buffer.server, path, session.buffer.shape);
      const typed = session.valueAt(path);
      if (same(typed, saved)) continue;
      channel.patch({ entry: target.entry, locale: pageLocale, path, previous: typeof saved === "string" ? saved : "", value: typeof typed === "string" ? typed : "" });
    }
  });
  useEffect(() => {
    if (current) drawUnsaved();
  }, [current, drawUnsaved]);
  const loaded = useCallback(() => {
    drawUnsaved();
    if (!session.dirty) void session.reread();
  }, [session, drawUnsaved]);
  const retry = useCallback(() => void session.retry(), [session]);

  const read = useCallback(
    (): PointedSession => ({ type: type.key, values: session.values, title: titleOf(type, session.values) ?? session.sys.title ?? null, flush: () => session.saved() }),
    [session, type],
  );
  // A field opened over the page (M23): the lease is taken and the draft read again as it opens, as an edit in place does;
  // one that can't be changed (someone else has the entry, no permission) shows read-only and takes nothing.
  const nameOf = useCallback(
    (path: string) =>
      placeField(model, type, (at) => session.valueAt(at), path, { label: (owner, def) => fieldLabel(model, owner, def, builtInLabel(t)), item: (position) => t("editor.item.numbered", { position }) })?.label ?? null,
    [model, type, session, t],
  );
  const openPath = field?.path ?? null;
  const starts = useLatest(() => {
    setSaid("");
    if (readOnly) return;
    setEdited(true);
    if (!session.dirty) void session.reread();
  });
  useEffect(() => {
    if (openPath !== null) starts();
  }, [openPath, starts]);
  // The assistant (M22): the entry of the page shown goes into each turn's context, and its writes to it at this layer
  // make the session read the draft again (what is being edited on the page is kept and rebased, as in the form).
  useAssistantLink(current ? { entry: target.entry, type: type.key, locale: target.locale, changeset: target.changeset } : null, () => void session.reread());

  const typed = titleOf(type, session.values);
  const title = typed !== null && typed.trim().length > 0 ? typed : (session.sys.title ?? t("entry.untitled"));
  const held = session.heldAt()[0];
  const needsPath = held ? pathOf(held.change) : (session.conflictList()[0]?.path ?? null);
  const needsLabel =
    needsPath === null ? "" : pathLabel(model, type, session.values, session.buffer.shape, needsPath) || pathLabel(model, type, session.buffer.server, session.buffer.shape, needsPath);
  const needs = useMemo(() => (needsPath === null ? null : { path: needsPath, label: needsLabel }), [needsPath, needsLabel]);
  const state = edited ? session.state : null;
  useLayoutEffect(() => register(id, { session, model, type, title, target }), [register, id, session, model, type, title, target]);
  useLayoutEffect(() => () => register(id, null), [register, id]);
  useEffect(() => {
    onView(id, { key: id, entry: target.entry, target, place, fields, onEdit, endEdit, title, editing, state, heldBy, needs, kept, retry, loaded, read, nameOf });
  }, [onView, id, target, place, fields, onEdit, endEdit, title, editing, state, heldBy, needs, kept, retry, loaded, read, nameOf]);
  useEffect(() => () => onView(id, null), [onView, id]);
  if (field === null) return null;
  return (
    <FormContext.Provider value={ctx}>
      <FieldSurface
        key={field.region.path}
        open={field}
        type={type}
        target={target}
        channel={channel}
        why={heldBy !== null ? t("fullScreen.heldBy", { name: heldBy }) : readOnly ? (lapsed ? t(lapsed.removed ? "fullScreen.field.rolesRemoved" : "fullScreen.field.signInAgain", { provider: lapsed.provider }) : t("fullScreen.field.readOnly")) : null}
        said={said}
        control={surface}
        onWiden={(path) => changeField((open) => ({ ...open, path }))}
        onEditor={() => onEditor.current?.(field.path)}
        onClose={(back) => {
          setField(null);
          if (back) onClosed.current?.(field);
        }}
      />
    </FormContext.Provider>
  );
}
