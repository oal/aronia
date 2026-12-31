// Edits from the page (M17-C, docs/spec/13-admin.md#on-the-page), for any editor session: the fields the page may edit
// in place (`aronia:fields`: plain text the person may write, labelled in the admin's language) and the one edit open on
// the page (M17-C2: only a `start` after the person's activation in the frame opens it; its inputs need the activation
// and its field; its commit or cancel needs neither and writes only while the field holds what the page last set). The
// entry editor uses it beside its form. Values go
// through `set`, exactly as typing in the field does (an emptied nullable field is null; the slug follows the title),
// unless someone else changed the field since the page showed it: the page keeps its text while it is edited, so what
// is typed there then is a conflict (`EditorSession.collide`), as it would be in the form. An edit reads the draft again as it starts.
// Holds no rule: what is written is still the core's to accept.
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { builtInLabel } from "../../components/fieldLabels.js";
import { isMac } from "../../components/CommandPalette.js";
import { useI18n } from "../../i18n/i18n.js";
import { fieldLabel, type FormModel, type TypeDef } from "../../model/form.js";
import type { Claims } from "../claims.js";
import type { EditorSession, EditorTarget } from "../session.js";
import { editorRegistry } from "../useFormValue.js";
import type { PageEdit, PageFields, PreviewChannel } from "./link.js";
import { onPageFields, type OnPageField } from "./pageFields.js";

export interface PageEditOptions {
  session: EditorSession;
  model: FormModel;
  type: TypeDef;
  target: EditorTarget;
  readOnly: boolean;
  /** Top fields whose permission the person lacks. */
  readOnlyFields: ReadonlySet<string>;
  /** Top fields someone else has claimed. */
  claims: Claims;
  /** Sets a value as typing in its field does (the form's `set`). */
  set: (path: string, value: JsonValue) => void;
  channel: PreviewChannel | null;
  /** An edit opened on the page (its field, which the caller marks or names). */
  onStart?: (field: OnPageField) => void;
  /** The open edit ended (committed, cancelled, or its end never came). */
  onEnd?: () => void;
}

/** A stable callback that always runs the latest `fn`. */
function useLatest<A extends unknown[]>(fn: (...args: A) => void): (...args: A) => void {
  const ref = useRef(fn);
  useLayoutEffect(() => {
    ref.current = fn;
  });
  return useCallback((...args: A) => ref.current(...args), []);
}

function textOf(value: JsonValue | undefined): string {
  return typeof value === "string" ? value : "";
}

/**
 * The fields to offer the page (`fields`, the same object while nothing about them changes), what an edit from the page
 * does (`onEdit`), whether one is open there (`editing`), and `endEdit` for a page that loaded again or a frame that went away (the open edit ends there).
 */
export function usePageEdits({ session, model, type, target, readOnly, readOnlyFields, claims, set, channel, onStart, onEnd }: PageEditOptions) {
  const { t } = useI18n();
  const pageLocale = type.localized ? target.locale : null;
  const list = onPageFields(model, type, session.values, editorRegistry(), {
    readOnly,
    goesOn: session.goesOn,
    readOnlyFields,
    claims,
    label: (owner, field) => fieldLabel(model, owner, field, builtInLabel(t)),
  });
  const listKey = JSON.stringify(list.map((f) => [f.path, f.label, f.multiLine]));
  const defs = useRef(new Map<string, OnPageField>());
  defs.current = new Map(list.map((f) => [f.path, f]));
  const fields = useMemo(
    (): PageFields => ({
      entry: target.entry,
      locale: pageLocale,
      editable: (JSON.parse(listKey) as [string, string, boolean][]).map(([path, label, multiLine]) => ({ path, label, multiLine })),
      messages: {
        start: t("preview.edit.start", { label: "{label}" }),
        startMultiLine: t("preview.edit.startMultiLine", { label: "{label}" }),
        commit: t("preview.edit.commit", { label: "{label}" }),
        cancel: t("preview.edit.cancel"),
        linkHint: t("preview.edit.linkHint", { key: isMac() ? "Option" : "Alt" }),
        followHint: t("preview.edit.followHint"),
      },
    }),
    [target.entry, pageLocale, listKey, t],
  );
  // The one edit open on the page: its field, the text the page showed as it started, and the last value it
  // set. What the field held then is the session's (`placeOrigin`): it may have been behind the page.
  const [editing, setEditing] = useState(false);
  const open = useRef<{ path: string; seen: string; last: string | null; nullable: boolean } | null>(null);
  // The edit on the page ended (or its end never arrived: the page loaded again, the frame went away): its state goes.
  // What it set stays (a draft like any other, in the history), written at once.
  const endEdit = useLatest(() => {
    if (open.current === null) return;
    open.current = null;
    setEditing(false);
    session.closePlace();
    session.leaveField();
    onEnd?.();
    void session.flush();
  });
  const onEdit = useLatest((edit: PageEdit, active: boolean) => {
    const def = defs.current.get(edit.path);
    if (!def) return;
    const current = textOf(session.valueAt(edit.path));
    const setText = (value: string) => {
      // As the text editor does: an emptied nullable field is null.
      const next = value.length === 0 && def.field.nullable ? null : value;
      if (session.placeMoved) {
        session.collide(next);
        return;
      }
      channel?.patch({ entry: target.entry, locale: pageLocale, path: edit.path, previous: current, value });
      set(edit.path, next);
    };
    if (edit.phase === "start") {
      if (!active) return;
      endEdit();
      open.current = { path: edit.path, seen: edit.value, last: null, nullable: def.field.nullable };
      setEditing(true);
      session.openPlace(edit.path, edit.value);
      // Someone else may have saved since the session last read the draft (the page follows at once).
      void session.reread();
      onStart?.(def);
      return;
    }
    const state = open.current;
    if (state === null || state.path !== edit.path) return;
    const typed = edit.value !== (state.last ?? state.seen);
    const start = textOf(session.placeOrigin);
    switch (edit.phase) {
      case "input":
        if (!active) return;
        if (typed) setText(edit.value);
        state.last = edit.value;
        return;
      case "commit":
        // Written only while the field is as the page left it, or (changed by someone else) as a conflict.
        if (typed && (session.placeMoved || current === (state.last ?? start))) setText(edit.value);
        endEdit();
        return;
      case "cancel":
        if (state.last !== null) {
          if (session.placeMoved) session.uncollide();
          else if (current === state.last) setText(start);
        }
        endEdit();
        return;
    }
  });
  // The open edit's field was taken away while it was open (a permission gone, the field no longer offered; one open as
  // someone else takes over stays offered until the edit ends): the edit ends here, since the page's own cancel would now be refused, and the field goes
  // back to what it held when the edit started, as a cancel does (only while it still holds what the page set last).
  // A layout effect, so it runs before the session's passive `setReadOnly(true)` would refuse the revert.
  const listPaths = useMemo(() => new Set((JSON.parse(listKey) as [string][]).map(([path]) => path)), [listKey]);
  useLayoutEffect(() => {
    const state = open.current;
    if (state === null || listPaths.has(state.path)) return;
    const current = textOf(session.valueAt(state.path));
    const start = textOf(session.placeOrigin);
    if (state.last !== null && !session.placeMoved && current === state.last && current !== start) {
      channel?.patch({ entry: target.entry, locale: pageLocale, path: state.path, previous: current, value: start });
      set(state.path, start.length === 0 && state.nullable ? null : start);
    }
    endEdit();
  }, [listPaths, session, channel, target.entry, pageLocale, set, endEdit]);
  return { fields, onEdit, endEdit, editing };
}

/** How long the person has been still (no edit open, everything saved) before the page goes to a changed address: they may be going from one text to the next. */
export const ADDRESS_WAIT_MS = 1_000;

/**
 * The address the page is shown at: the entry's (`address`), but a changed one only once the person has been still
 * (`settled`) for a moment. Going there loads the page anew, which would end an edit on it and lose what is typed next.
 */
export function useSettledAddress(address: string | null, settled: boolean): string | null {
  const [taken, setTaken] = useState(address);
  useEffect(() => {
    if (!settled || taken === address) return;
    const timer = setTimeout(() => setTaken(address), ADDRESS_WAIT_MS);
    return () => clearTimeout(timer);
  }, [address, settled, taken]);
  return taken;
}
