// Leaving an open form (docs/spec/13-admin.md#saving) while something typed isn't saved: what it is, in words (each
// place by its fields' labels), the notice above the form that lists held refusals and conflicts without a field of
// their own, and the check that runs before the form closes, whether the person navigates away or switches where the
// tab's edits go: what isn't written is written first, its answer taken while the form is open, and only then, if
// something still isn't saved, the person chooses to keep editing, copy it, or discard it and go. Shared by the entry
// editor and the picker's Create new form. Holds no rule.
import { useBlocker } from "@tanstack/react-router";
import { Fragment, useCallback, useEffect, useId, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import type { JsonValue } from "@aronia-cms/client";
import { toMarkdown, toPlainText, type RichText } from "@aronia-cms/richtext";
import { useWorkingIn } from "../app.js";
import { Button, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { isObject, type JsonObject } from "../model/diff.js";
import { fieldLabel, typeLabel, type FieldDef, type FieldOwner, type FormModel, type TypeDef } from "../model/form.js";
import { childPath, getAt, parsePath, pathOf, type Shape } from "../model/patch.js";
import { ValuePreview } from "./fields.js";
import { actorName } from "../model/review.js";
import { letGo } from "./handOver.js";
import type { EditorMode, EditorSearch } from "./search.js";
import type { ConflictView, EditorSession, EditorTarget } from "./session.js";

/** An open form, as the leave check names what isn't saved in it. */
export interface OpenForm {
  session: EditorSession;
  model: FormModel;
  type: TypeDef;
  /** The entry's title, where more than one entry may be open (the full-screen preview). */
  title?: string;
}

/**
 * The question before open forms are left: `ask` writes what isn't written yet and resolves whether the person may go,
 * asking them only when something still isn't saved. One question at a time: a new one answers the last with staying.
 */
export function useLeaveQuestion(kind: "leave" | "switch"): { ask: (forms: readonly OpenForm[]) => Promise<boolean>; cancel: () => void; dialog: ReactNode } {
  const [open, setOpen] = useState<{ forms: readonly OpenForm[]; answer: (go: boolean) => void } | null>(null);
  const pending = useRef<((go: boolean) => void) | null>(null);
  const cancel = useCallback(() => pending.current?.(false), []);
  const ask = useCallback(
    async (forms: readonly OpenForm[]) => {
      await Promise.all(forms.map((f) => f.session.flush()));
      const unsaved = forms.filter((f) => f.session.unsaved);
      if (unsaved.length === 0) return true;
      cancel();
      return new Promise<boolean>((resolve) => {
        const answer = (go: boolean) => {
          pending.current = null;
          setOpen(null);
          resolve(go);
        };
        pending.current = answer;
        setOpen({ forms: unsaved, answer });
      });
    },
    [cancel],
  );
  const dialog = <LeaveDialog isOpen={open !== null} kind={kind} forms={open?.forms ?? []} onKeep={() => open?.answer(false)} onDiscard={() => open?.answer(true)} />;
  return { ask, cancel, dialog };
}

/**
 * The leave check of an open form: before navigating away (the router's blocker, and the browser's own prompt on
 * unload) and before the working-in switch moves the tab's edits elsewhere (`useWorkingIn().guard`). Returns the two
 * dialogs to render. `passed`: the address has already moved on (the form stays on screen while the next entry is
 * read), so there is nothing left to ask. Text that isn't a value yet is asked about too, wherever its field would go: with
 * the form, or with a mode that draws the fields anew.
 */
export function useLeaveCheck(session: EditorSession, target: EditorTarget, model: FormModel, type: TypeDef, passed = false, fields: FormFields = NO_FIELDS): ReactNode {
  const { guard } = useWorkingIn();
  const leaving = useLeaveQuestion("leave");
  const switching = useLeaveQuestion("switch");
  const form = useMemo((): OpenForm => ({ session, model, type }), [session, model, type]);
  const { ask: askSwitch, cancel: cancelSwitch } = switching;
  const { any } = fields;
  const [answer, setAnswer] = useState<{ give: (go: boolean) => void } | null>(null);
  const waiting = useRef<((go: boolean) => void) | null>(null);
  const askUnfinished = useCallback(async () => {
    waiting.current?.(false);
    if (!any()) return true;
    return new Promise<boolean>((resolve) => {
      const give = (go: boolean) => {
        waiting.current = null;
        setAnswer(null);
        resolve(go);
      };
      waiting.current = give;
      setAnswer({ give });
    });
  }, [any]);
  // The layer a switch was allowed to: the address that follows doesn't ask again.
  const switched = useRef<string | null | undefined>(undefined);
  useEffect(() => {
    const unregister = guard(async (next) => {
      if (passed || next === target.changeset) return true;
      const asked = session.unsaved;
      if (!(await askSwitch([form])) || (!asked && !(await askUnfinished()))) return false;
      switched.current = next;
      return true;
    });
    return () => {
      unregister();
      cancelSwitch();
    };
  }, [guard, form, session, target.changeset, passed, askSwitch, cancelSwitch, askUnfinished]);
  // Leaving with unsent changes: written first; asked only when they still can't be.
  useBlocker({
    shouldBlockFn: async (to) => {
      const stays = samePart(to);
      const { mode, changeset } = to.next.search as EditorSearch;
      if (stays) return fields.redrawn(mode ?? null) && !(await askUnfinished());
      if (session.unsaved && !(await leaving.ask([form]))) return true;
      if (switched.current === (changeset ?? null)) return false;
      return !(await askUnfinished());
    },
    enableBeforeUnload: () => session.unsaved || any(),
    disabled: passed,
  });
  return (
    <>
      {leaving.dialog}
      {switching.dialog}
      <UnfinishedDialog isOpen={answer !== null} onKeep={() => answer?.give(false)} onDiscard={() => answer?.give(true)} />
    </>
  );
}

/** What the leave check asks of the form's fields. */
export interface FormFields {
  /** Whether one holds text that isn't a value yet. */
  any: () => boolean;
  /** Whether the mode an address names draws the fields anew. */
  redrawn: (mode: EditorMode | null) => boolean;
}

const NO_FIELDS: FormFields = { any: () => false, redrawn: () => false };

/** Before a field goes with text in it that isn't a value yet ("12x" in a number): going on is the first answer. */
export function UnfinishedDialog({ isOpen, onKeep, onDiscard }: { isOpen: boolean; onKeep: () => void; onDiscard: () => void }) {
  const { t } = useI18n();
  return (
    <ModalOverlay
      className="modal-overlay"
      isOpen={isOpen}
      onOpenChange={(open) => {
        if (!open) onKeep();
      }}
    >
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="unfinished-dialog">
          <Heading slot="title" className="dialog-title">
            {t("editor.unfinished.title")}
          </Heading>
          <div className="dialog-body">
            <p>{t("fullScreen.field.unfinished")}</p>
          </div>
          <div className="dialog-actions">
            <Button variant="primary" onPress={onKeep} autoFocus>
              {t("fullScreen.field.goOn")}
            </Button>
            <Button variant="danger" onPress={onDiscard}>
              {t("editor.leave.confirm")}
            </Button>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** Whether the person stays with the same entry, language and layer (another mode, or a field of it): the form stays open. */
function samePart({ current, next }: { current: { pathname: string; search: unknown }; next: { pathname: string; search: unknown } }): boolean {
  const part = ({ pathname, search }: { pathname: string; search: unknown }) => {
    const { locale, changeset } = search as EditorSearch;
    return [pathname, locale ?? "", changeset ?? ""].join("|");
  };
  return part(current) === part(next);
}

/** Whether a value is a rich-text document (the stored format). */
function isRichText(value: JsonValue | undefined): value is JsonObject {
  return isObject(value) && value["type"] === "doc" && Array.isArray(value["content"]);
}

/** Rich text as Markdown, which pastes back into the editor as what it was (paste reads Markdown); what Markdown drops goes to `warnings`. */
function richTextAsMarkdown(doc: JsonObject, warnings?: string[]): string {
  try {
    return toMarkdown(doc as unknown as RichText, warnings === undefined ? {} : { warnings });
  } catch {
    return toPlainText(doc as unknown as RichText);
  }
}

/** A value typed in the form as text to paste back: a string as it is, rich text as Markdown, anything else as JSON. */
export function valueAsText(value: JsonValue | undefined, warnings?: string[]): string {
  return typeof value === "string" ? value : isRichText(value) ? richTextAsMarkdown(value, warnings) : JSON.stringify(value ?? null, null, 2);
}

/** The places whose changes didn't arrive (waiting, or sent without an answer), each once. */
function unsentPaths(session: EditorSession): string[] {
  const { inflight, pending } = session.buffer;
  return [...new Set([...(inflight?.changes ?? []), ...pending].map(pathOf))];
}

/** Such a place in words (an item removed here is named as it was saved). */
function unsentLabel(session: EditorSession, model: FormModel, type: TypeDef, path: string): string {
  const shape = session.buffer.shape;
  return pathLabel(model, type, session.values, shape, path) || pathLabel(model, type, session.buffer.server, shape, path);
}

/** What isn't saved, as text to paste elsewhere: each place in words and the value typed there (rich text as Markdown). */
export function unsavedText(session: EditorSession, model: FormModel, type: TypeDef, warnings?: string[]): string {
  const values = session.values;
  const shape = session.buffer.shape;
  const lines = session.heldAt().map((h) => `${pathLabel(model, type, values, shape, pathOf(h.change))}: ${valueAsText(h.change.kind === "op" ? (h.change.op.op === "insert" ? h.change.op.value : null) : h.change.value, warnings)}`);
  for (const path of unsentPaths(session)) lines.push(`${unsentLabel(session, model, type, path)}: ${valueAsText(session.valueAt(path), warnings)}`);
  for (const c of session.conflictList()) {
    const where = pathLabel(model, type, values, shape, c.path) || pathLabel(model, type, session.buffer.server, shape, c.path);
    lines.push(`${where}: ${valueAsText(c.mine, warnings)}`);
  }
  return lines.join("\n\n");
}

const noForms: readonly OpenForm[] = [];

/** Copies what forms hold that isn't saved, and says so; without the clipboard it shows the text to copy by hand. */
function useCopyUnsaved(forms: readonly OpenForm[]): { copy: () => Promise<void>; feedback: ReactNode; warning: ReactNode } {
  const { t } = useI18n();
  const id = useId();
  const [copied, setCopied] = useState<"no" | "yes" | "manual">("no");
  const none = forms.length === 0;
  useEffect(() => {
    if (none) setCopied("no");
  }, [none]);
  const warnings: string[] = [];
  const text = forms.map((f) => [f.title, unsavedText(f.session, f.model, f.type, warnings)].filter(Boolean).join("\n\n")).join("\n\n");
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      setCopied("yes");
    } catch {
      // Without the clipboard (permissions, an older browser): the text, selected, to copy by hand.
      setCopied("manual");
    }
  };
  const feedback =
    copied === "yes" ? (
      <p role="status" className="muted">
        {t("editor.leave.copied")}
      </p>
    ) : copied === "manual" ? (
      <div className="field">
        <label className="field-label" htmlFor={id}>
          {t("editor.leave.copyHere")}
        </label>
        <textarea id={id} className="input textarea leave-copy" readOnly value={text} rows={6} onFocus={(e) => e.currentTarget.select()} autoFocus />
      </div>
    ) : null;
  const warning = warnings.includes("newTab") ? (
    <p className="muted" data-testid="leave-markdown-warning">
      {t("editor.leave.markdownNewTab")}
    </p>
  ) : null;
  return { copy, feedback, warning };
}

/**
 * An edit handed over from the full-screen preview that no form could take (the entry couldn't be read, or its form
 * opened in another layer): what it holds, to copy or discard. Leaving asks about it first, and then it is gone.
 */
export function WaitingNotice({ form }: { form: OpenForm }) {
  const { t } = useI18n();
  const { session } = form;
  useSyncExternalStore(session.subscribe, session.getVersion, session.getVersion);
  const forms = useMemo(() => [form], [form]);
  const { copy, feedback, warning } = useCopyUnsaved(forms);
  const leaving = useLeaveQuestion("leave");
  useBlocker({
    shouldBlockFn: async (to) => {
      if (samePart(to)) return false;
      if (session.unsaved && !(await leaving.ask(forms))) return true;
      letGo(session);
      return false;
    },
    enableBeforeUnload: () => session.unsaved,
  });
  if (!session.unsaved) return leaving.dialog;
  return (
    <>
      <Notice tone="danger" role="alert" testId="waiting-edit" title={form.title ? t("editor.waiting.title", { title: form.title }) : t("editor.leave.what")}>
        <p>{t("editor.waiting.text")}</p>
        <UnsavedList form={form} />
        {warning}
        {feedback}
        <div className="buttons">
          <Button size="sm" icon="copy" onPress={() => void copy()}>
            {t("editor.leave.copy")}
          </Button>
          <Button size="sm" variant="quiet" onPress={() => letGo(session)}>
            {t("refused.discardAll")}
          </Button>
        </div>
      </Notice>
      {leaving.dialog}
    </>
  );
}

/**
 * Leaving the form (`leave`: another page; `switch`: another layer through the working-in switch) while something
 * isn't saved: what, with the person's choice to keep editing, copy it (to paste where they are going), or discard it
 * and go. Keep editing is the default; nothing typed goes without this choice.
 */
export function LeaveDialog({
  isOpen,
  kind,
  forms,
  onKeep,
  onDiscard,
}: {
  isOpen: boolean;
  kind: "leave" | "switch";
  /** The forms with something not saved. */
  forms: readonly OpenForm[];
  onKeep: () => void;
  onDiscard: () => void;
}) {
  const { t } = useI18n();
  const { copy, feedback, warning } = useCopyUnsaved(isOpen ? forms : noForms);
  return (
    <ModalOverlay
      className="modal-overlay"
      isOpen={isOpen}
      onOpenChange={(open) => {
        if (!open) onKeep();
      }}
    >
      <Modal className="modal modal-wide">
        <Dialog role="alertdialog" className="dialog" data-testid="leave-dialog" data-kind={kind}>
          <Heading slot="title" className="dialog-title">
            {t(kind === "switch" ? "editor.leave.switchTitle" : "editor.leave.title")}
          </Heading>
          <div className="dialog-body">
            <p>{t(kind === "switch" ? "editor.leave.switchText" : "editor.leave.text")}</p>
            {forms.map((form, i) => (
              <Fragment key={i}>
                {form.title !== undefined ? (
                  <p className="unsaved-entry">
                    <strong>{form.title}</strong>
                  </p>
                ) : null}
                <UnsavedList form={form} />
              </Fragment>
            ))}
            {warning}
            {feedback}
          </div>
          <div className="dialog-actions">
            <Button variant="primary" onPress={onKeep} autoFocus>
              {t("editor.leave.keep")}
            </Button>
            <Button icon="copy" onPress={() => void copy()}>
              {t("editor.leave.copy")}
            </Button>
            <Button variant="danger" onPress={onDiscard}>
              {t(kind === "switch" ? "editor.leave.switchConfirm" : "editor.leave.confirm")}
            </Button>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** What a form holds that isn't saved: each place in words, with why. */
function UnsavedList({ form: { session, model, type, title } }: { form: OpenForm }) {
  const { t } = useI18n();
  const held = session.heldAt();
  const conflicts = session.conflictList();
  const unsent = unsentPaths(session);
  if (held.length === 0 && conflicts.length === 0 && unsent.length === 0) return null;
  const values = session.values;
  const shape = session.buffer.shape;
  return (
    <ul className="unsaved-list" aria-label={title ?? t("editor.leave.what")} data-testid="leave-unsaved">
      {held.map((h, i) => (
        <li key={`h${i}`}>
          <strong>{pathLabel(model, type, values, shape, pathOf(h.change))}</strong>: {h.refusal.message}
        </li>
      ))}
      {unsent.map((path) => (
        <li key={`u${path}`}>
          <strong>{unsentLabel(session, model, type, path)}</strong>: {t("editor.save.unsaved")}
        </li>
      ))}
      {conflicts.map((c) => (
        <li key={`c${c.path}`}>
          <strong>{pathLabel(model, type, values, shape, c.path) || pathLabel(model, type, session.buffer.server, shape, c.path)}</strong>:{" "}
          {c.by ? t("conflict.changedBy", { name: actorName(c.by, { t }) }) : t("conflict.changed")}
        </li>
      ))}
    </ul>
  );
}

/** A path in words: the fields' labels (and an item's component type) from the top field down, `Sections › Banner › Headline`. */
export function pathLabel(model: FormModel, type: TypeDef, values: JsonObject, shape: Shape | undefined, path: string): string {
  const names: string[] = [];
  let defs: readonly FieldDef[] = type.fields;
  let owner: FieldOwner = { type: type.key };
  let last: FieldDef | undefined;
  let prefix = "";
  const enter = (typeKey: string | null) => {
    if (typeKey) names.push(typeLabel(model, typeKey));
    defs = typeKey ? (model.types.get(typeKey)?.fields ?? []) : [];
    owner = { type: typeKey ?? "" };
  };
  for (const step of parsePath(path)) {
    if ("key" in step) {
      prefix += `[k:${step.key}]`;
      const item = getAt(values, prefix, shape);
      if (last?.kind === "objects") {
        defs = model.objects.get(last.object ?? "")?.fields ?? [];
        owner = { object: last.object ?? "", usedIn: null };
      } else enter(isObject(item) && typeof item["type"] === "string" ? item["type"] : null);
      continue;
    }
    const def = defs.find((f) => f.key === step.field);
    if (!def) {
      names.push(step.field);
      break;
    }
    names.push(fieldLabel(model, owner, def));
    prefix = childPath(prefix, step.field);
    last = def;
    if (def.kind === "object") {
      defs = model.objects.get(def.object ?? "")?.fields ?? [];
      owner = { object: def.object ?? "", usedIn: null };
    } else if (def.kind === "component") {
      const value = getAt(values, prefix, shape);
      enter(isObject(value) && typeof value["type"] === "string" ? value["type"] : null);
    }
  }
  return names.join(" › ");
}

/** A conflict that has no field row to show on: an item removed (by you or by them), or a place that went. */
function looseConflict(c: ConflictView): boolean {
  return c.gone === true || c.op !== undefined || c.path.endsWith("]");
}

/**
 * What isn't saved and needs the person: changes the core refused (their values still in the form, each named with
 * what the core said), and conflicts that have no field to show on. Nothing typed is dropped without a choice.
 */
export function UnsavedNotice({ session, model, type }: { session: EditorSession; model: FormModel; type: TypeDef }) {
  const { t } = useI18n();
  const held = session.heldAt();
  const loose = session.conflictList().filter(looseConflict);
  if (held.length === 0 && loose.length === 0) return null;
  const values = session.values;
  const shape = session.buffer.shape;
  return (
    <Notice tone="danger" role="alert" testId="unsaved-changes" title={t("refused.summary", { count: held.length + loose.length })}>
      {held.length > 0 ? (
        <>
          <p>{t("refused.summaryText")}</p>
          <ul className="unsaved-list">
            {held.map((h, i) => (
              <li key={i} data-reason={h.refusal.reason ?? h.refusal.code}>
                <strong>{pathLabel(model, type, values, shape, pathOf(h.change))}</strong>: {h.refusal.message}
              </li>
            ))}
          </ul>
          {session.readOnly ? null : (
            <div className="buttons">
              <Button size="sm" onPress={() => session.retryHeld()}>
                {t("refused.retryAll")}
              </Button>
              <Button size="sm" variant="quiet" onPress={() => session.discardHeld()}>
                {t("refused.discardAll")}
              </Button>
            </div>
          )}
        </>
      ) : null}
      {loose.map((c) => (
        <div key={c.path} className="conflict" data-testid="loose-conflict">
          <p className="conflict-title">
            <strong>{pathLabel(model, type, session.buffer.server, shape, c.path) || pathLabel(model, type, values, shape, c.path)}</strong>
            {": "}
            {c.op
              ? c.by
                ? t("conflict.removedChangedBy", { name: actorName(c.by, { t }) })
                : t("conflict.removedChanged")
              : c.by
                ? t("conflict.goneBy", { name: actorName(c.by, { t }) })
                : t("conflict.gone")}
          </p>
          {c.op ? null : (
            <div className="conflict-side">
              <span className="conflict-label">{t("conflict.yours")}</span>
              <ValuePreview field={looseField} value={c.mine} />
            </div>
          )}
          {session.readOnly ? null : (
            <div className="buttons">
              {c.op ? (
                <Button size="sm" variant="primary" onPress={() => session.keepMine(c.path)}>
                  {t("conflict.removeAnyway")}
                </Button>
              ) : null}
              <Button size="sm" onPress={() => session.takeTheirs(c.path)}>
                {c.op ? t("conflict.keepIt") : t("conflict.dismiss")}
              </Button>
            </div>
          )}
        </div>
      ))}
    </Notice>
  );
}

/** How a loose conflict's value previews (as JSON: what it was in is gone, so its field's editor isn't at hand). */
const looseField: FieldDef = {
  key: "value",
  kind: "json",
  format: null,
  required: false,
  nullable: true,
  localized: false,
  default: null,
  constraints: {},
  builtIn: false,
  label: null,
  description: null,
  group: null,
  order: null,
  index: 0,
  hidden: false,
  readOnly: true,
  retired: false,
  computed: false,
  multiLine: false,
  targets: [],
  components: [],
  object: null,
  enum: null,
  item: null,
  requiresPermission: null,
  allow: null,
};

