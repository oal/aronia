// The admin's create dialogs for a section (ADR 0047, docs/spec/13-admin.md#extensions): one New entry or New redirect
// request at a time, drawn by the section's host so it outlives the row that asked. It closes when the section's path
// changes, the section fails or is left, and resolves the request with what was made (or null), waiting for a running
// create to end. RedirectDialog is loaded lazily: it brings the entry picker and every field editor.
import { createContext, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from "react";
import type { MadeEntry, NewEntryValues, NewRedirectValues } from "@aronia-cms/admin-extensions";
import { whenFocusIsLost } from "../../components/focus.js";
import { lazyPage } from "../../lazyPage.js";
import type { FormModel, TypeDef } from "../../model/form.js";
import { NewEntryDialog } from "../../pages/content/NewEntry.js";
import { useSectionName } from "./context.js";
import { useSectionPath } from "./runtime.js";

export type CreateRequest =
  | {
      kind: "entry";
      values: NewEntryValues;
      types: readonly TypeDef[];
      model: FormModel;
      site: string;
      changeset: string | null;
      locale: string | null;
    }
  | { kind: "redirect"; values: NewRedirectValues; model: FormModel; site: string };

export interface CreateDialogsApi {
  open: (request: CreateRequest) => Promise<MadeEntry | null>;
  isBusy: () => boolean;
}

export const CreateDialogsContext = createContext<CreateDialogsApi | null>(null);

export const LazyRedirectDialog = lazyPage(() => import("../../pages/content/RedirectDialog.js").then((module) => ({ default: module.RedirectDialog })));

interface Pending {
  made: MadeEntry | null;
  busy: boolean;
  closed: boolean;
  /** The section path the request was opened on. */
  path: string;
  resolve: (made: MadeEntry | null) => void;
}

/** The section's heading, ready to take the focus. */
function heading(): HTMLElement | null {
  const found = document.querySelector<HTMLElement>('[data-testid="section-root"] h1') ?? document.querySelector<HTMLElement>("#main h1");
  if (found !== null && !found.hasAttribute("tabindex")) found.setAttribute("tabindex", "-1");
  return found;
}

/** Holds a section's one create dialog, and gives the hooks that open it. */
export function CreateDialogs({ children }: { children: ReactNode }): ReactNode {
  const section = useSectionName("CreateDialogs");
  const path = useSectionPath(section);
  const pathKey = JSON.stringify(path);
  const lastPath = useRef(pathKey);
  const currentPath = useRef(pathKey);
  currentPath.current = pathKey;
  const [request, setRequest] = useState<{ key: number; value: CreateRequest } | null>(null);
  const [isOpen, setIsOpen] = useState(false);
  const pending = useRef<Pending | null>(null);
  const mounted = useRef(true);
  const stopFocus = useRef<(() => void) | null>(null);
  const nextKey = useRef(0);

  const finish = useCallback(() => {
    const now = pending.current;
    if (now === null) return;
    pending.current = null;
    if (mounted.current) {
      setRequest(null);
      setIsOpen(false);
    }
    now.resolve(now.made);
  }, []);

  const close = useCallback(() => {
    const now = pending.current;
    if (now === null || now.closed) return;
    now.closed = true;
    if (mounted.current) {
      setRequest(null);
      setIsOpen(false);
      stopFocus.current?.();
      stopFocus.current = whenFocusIsLost(heading);
    }
    if (!now.busy) finish();
  }, [finish]);

  const open = useCallback((next: CreateRequest): Promise<MadeEntry | null> => {
    if (pending.current !== null) return Promise.resolve(null);
    stopFocus.current?.();
    stopFocus.current = null;
    return new Promise<MadeEntry | null>((resolve) => {
      if (!mounted.current) {
        resolve(null);
        return;
      }
      pending.current = { made: null, busy: false, closed: false, path: currentPath.current, resolve };
      // Each request gets its own key, so a new dialog never keeps the previous one's state.
      setRequest({ key: ++nextKey.current, value: next });
      setIsOpen(true);
    });
  }, []);

  const onMade = useCallback((made: MadeEntry) => {
    if (pending.current !== null) pending.current.made = made;
  }, []);

  const onBusy = useCallback(
    (busy: boolean) => {
      const now = pending.current;
      if (now === null) return;
      now.busy = busy;
      if (now.closed && !busy) finish();
    },
    [finish],
  );

  // Another page of the section closes the dialog it had open. A layout effect runs before the new page's own effect
  // opens one of its own; a dialog the new page has already opened on this path is kept.
  useLayoutEffect(() => {
    if (lastPath.current === pathKey) return;
    lastPath.current = pathKey;
    if (pending.current !== null && pending.current.path !== pathKey) close();
  }, [pathKey, close]);

  // Leaving the section, or failing, ends the pending request once a running create has ended. StrictMode runs
  // this cleanup right after the first setup and then sets the effect up again: a dialog the section opened in
  // its own effect is not ended then, only when the cleanup stays.
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      queueMicrotask(() => {
        if (mounted.current) return;
        stopFocus.current?.();
        stopFocus.current = null;
        const now = pending.current;
        if (now !== null && !now.closed) {
          now.closed = true;
          if (!now.busy) finish();
        }
      });
    };
  }, [finish]);

  const api = useMemo<CreateDialogsApi>(() => ({ open, isBusy: () => pending.current !== null }), [open]);
  return (
    <CreateDialogsContext.Provider value={api}>
      {children}
      {request?.value.kind === "entry" ? (
        <NewEntryDialog
          key={request.key}
          isOpen={isOpen}
          onClose={close}
          types={request.value.types}
          scope={{ model: request.value.model, site: request.value.site, changeset: request.value.changeset, locale: request.value.locale }}
          heading={request.value.values.heading}
          title={request.value.values.title}
          onMade={onMade}
          onBusyChange={onBusy}
        />
      ) : null}
      {request?.value.kind === "redirect" ? (
        <LazyRedirectDialog
          key={request.key}
          isOpen={isOpen}
          onClose={close}
          model={request.value.model}
          site={request.value.site}
          address={request.value.values}
          onMade={onMade}
          onBusyChange={onBusy}
        />
      ) : null}
    </CreateDialogsContext.Provider>
  );
}
