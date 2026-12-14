// Edits from the page (M17-C, docs/spec/13-admin.md#on-the-page), for any editor session: the fields the page may edit
// in place (`aronia:fields`: plain text the person may write, labelled in the admin's language) and the one edit open on
// the page (M17-C2: only a `start` after the person's activation in the frame opens it; its inputs need the activation
// and its field; its commit or cancel needs neither and writes only while the field holds what the page last set). The
// entry editor uses it beside its form, and the full-screen preview (M22-A) with a session that has no form. Values go
// through `set`, exactly as typing in the field does (an emptied nullable field is null; the slug follows the title).
// Holds no rule: what is written is still the core's to accept.
import { useCallback, useLayoutEffect, useMemo, useRef } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { builtInLabel } from "../../components/fieldLabels.js";
import { isMac } from "../../components/CommandPalette.js";
import { useI18n } from "../../i18n/i18n.js";
import { fieldLabel, type FormModel, type TypeDef } from "../../model/form.js";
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

/**
 * The fields to offer the page (`fields`, the same object while nothing about them changes), what an edit from the page
 * does (`onEdit`), and `endEdit` for a page that loaded again or a frame that went away (the open edit ends there).
 */
export function usePageEdits({ session, model, type, target, readOnly, readOnlyFields, set, channel, onStart, onEnd }: PageEditOptions) {
  const { t } = useI18n();
  const pageLocale = type.localized ? target.locale : null;
  const list = onPageFields(model, type, session.values, editorRegistry(), {
    readOnly,
    readOnlyFields,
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
      },
    }),
    [target.entry, pageLocale, listKey, t],
  );
  // The one edit open on the page: its field, the value the field had when it started, and the last value it set.
  const open = useRef<{ path: string; start: string; last: string | null; nullable: boolean } | null>(null);
  // The edit on the page ended (or its end never arrived: the page loaded again, the frame went away): its state goes.
  // What it set stays (a draft like any other, in the history), written at once.
  const endEdit = useLatest(() => {
    if (open.current === null) return;
    open.current = null;
    onEnd?.();
    void session.flush();
  });
  const onEdit = useLatest((edit: PageEdit, active: boolean) => {
    const def = defs.current.get(edit.path);
    if (!def || readOnly) return;
    const valueNow = session.valueAt(edit.path);
    const current = typeof valueNow === "string" ? valueNow : "";
    const setText = (value: string) => {
      if (value === current) return;
      channel?.patch({ entry: target.entry, locale: pageLocale, path: edit.path, previous: current, value });
      // As the text editor does: an emptied nullable field is null.
      set(edit.path, value.length === 0 && def.field.nullable ? null : value);
    };
    if (edit.phase === "start") {
      if (!active) return;
      endEdit();
      open.current = { path: edit.path, start: current, last: null, nullable: def.field.nullable };
      onStart?.(def);
      return;
    }
    const state = open.current;
    if (state === null || state.path !== edit.path) return;
    // The field as the page left it: what it set last, or the start before it set anything.
    const untouched = current === (state.last ?? state.start);
    switch (edit.phase) {
      case "input":
        if (!active) return;
        setText(edit.value);
        state.last = edit.value;
        return;
      case "commit":
        if (untouched) setText(edit.value);
        endEdit();
        return;
      case "cancel":
        if (untouched) setText(state.start);
        endEdit();
        return;
    }
  });
  // The open edit's field was taken away while it was open (a lease answered for someone else, a permission gone, the
  // field no longer offered): the edit ends here, since the page's own cancel would now be refused, and the field goes
  // back to what it held when the edit started, as a cancel does (only while it still holds what the page set last).
  // A layout effect, so it runs before the session's passive `setReadOnly(true)` would refuse the revert.
  const listPaths = useMemo(() => new Set((JSON.parse(listKey) as [string][]).map(([path]) => path)), [listKey]);
  useLayoutEffect(() => {
    const state = open.current;
    if (state === null || (!readOnly && listPaths.has(state.path))) return;
    const valueNow = session.valueAt(state.path);
    const current = typeof valueNow === "string" ? valueNow : "";
    if (state.last !== null && current === state.last && current !== state.start) {
      channel?.patch({ entry: target.entry, locale: pageLocale, path: state.path, previous: current, value: state.start });
      set(state.path, state.start.length === 0 && state.nullable ? null : state.start);
    }
    endEdit();
  }, [readOnly, listPaths, session, channel, target.entry, pageLocale, set, endEdit]);
  return { fields, onEdit, endEdit };
}
