import { createContext, useContext, useEffect, useMemo, useRef, type ReactNode } from "react";
import {
  editableAttributes,
  editableComponentAttributes,
  mountPreviewOverlay,
  startPreviewBridge,
  type ComponentField,
  type ComponentIn,
  type EditableAttributes,
  type EditableComponent,
  type EditableEntry,
  type FieldPath,
  type PreviewSession,
} from "@aronia-cms/preview";

const PreviewContext = createContext<PreviewSession | null>(null);

/** Provides the preview session (null outside preview) to `usePreview` and `useEditable`. */
export function PreviewProvider({ session, children }: { session: PreviewSession | null; children?: ReactNode }): ReactNode {
  return <PreviewContext.Provider value={session}>{children}</PreviewContext.Provider>;
}

/** The preview session, or null outside preview. */
export function usePreview(): PreviewSession | null {
  return useContext(PreviewContext);
}

/** `editable(entry, "heading")`, and `editable.component(entry, "sections", section, "headline")`, bound to preview. */
export interface Editable {
  <E extends EditableEntry>(entry: E, path: FieldPath<E>): EditableAttributes;
  component<E extends EditableEntry, F extends ComponentField<E>, C extends ComponentIn<E, F> & EditableComponent>(entry: E, field: F, component: C, path: FieldPath<C>): EditableAttributes;
}

/**
 * Visual-editing attributes (docs/spec/07-frontend.md#visual-editing): `data-aronia` in preview, nothing outside it.
 * A hook, because whether the page is in preview comes from the request (the provider), not from the entry.
 */
export function useEditable(): Editable {
  const active = usePreview() !== null;
  return useMemo(() => {
    const editable = (<E extends EditableEntry>(entry: E, path: FieldPath<E>) => editableAttributes(entry, path, active)) as Editable;
    editable.component = (entry, field, component, path) => editableComponentAttributes(entry, field, component, path, active);
    return editable;
  }, [active]);
}

/**
 * The preview badge, the editing overlay and the bridge that calls `refresh` when the stack's drafts change. Renders
 * nothing; does nothing outside preview.
 */
export function PreviewBridge({ refresh, streamUrl, exitUrl }: { refresh: () => void | Promise<void>; streamUrl?: string; exitUrl?: string }): ReactNode {
  const session = usePreview();
  // The same session again (each refresh's loaders read it anew) keeps the stream open: closing it for every refresh
  // would connect again each time, and the overlay would lose the admin's highlight. Its position is new with every
  // refresh and isn't part of that: the running bridge follows the stream's, and one that starts takes the position of
  // the page as it is then.
  const key = session ? JSON.stringify({ ...session, position: undefined }) : null;
  const latest = useRef({ session, refresh });
  latest.current = { session, refresh };
  useEffect(() => {
    const current = latest.current.session;
    if (!current) return;
    const unmount = mountPreviewOverlay({ session: current, ...(exitUrl ? { exitUrl } : {}) });
    const stop = startPreviewBridge({ position: current.position, refresh: () => latest.current.refresh(), ...(streamUrl ? { streamUrl } : {}) });
    return () => {
      stop();
      unmount();
    };
  }, [key, streamUrl, exitUrl]);
  return null;
}
