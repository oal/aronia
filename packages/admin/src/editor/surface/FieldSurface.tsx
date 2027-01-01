// A field opened over the page on the stage (M23, docs/spec/13-admin.md#on-the-page): the form's own rows for it, on the
// editor's one session (autosave as patches, leases, refusals and conflicts are the form's), in one of three surfaces: a
// popover beside its region, a modal dialog where the popover would cover the region, and on a phone a drawer from the
// bottom. Which one is settled until the person types; it never changes under their typing. Done, a click elsewhere on
// the page and a swipe down keep what was changed (it is in the draft already); Undo changes takes back what the person
// changed since the field opened (the session keeps what that is, `trackUndo`). Escape with changes asks inside the
// surface, and with none closes it. Something typed that isn't a value yet is in no draft, so whatever would close the
// field over it asks too. The same field is in the entry's form (All fields), so the rows here have ids of their own.
// Holds no rule: a field the person may not change is the form's read-only field, with why.
import { useCallback, useEffect, useImperativeHandle, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode, type Ref, type RefObject } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { builtInLabel } from "../../components/fieldLabels.js";
import { Icon } from "../../components/icons.js";
import { ProblemNotice } from "../../components/Problem.js";
import { Button } from "../../components/ui.js";
import { ClaimNote } from "../ClaimNote.js";
import { FormContext, InFieldSurfaceContext, RowIds, useForm, type FormContextValue } from "../context.js";
import { FieldProblems } from "../FieldProblems.js";
import { whyReadOnly } from "../Form.js";
import { putCaret, typeInto, type CaretPlace } from "../caretPlace.js";
import { focusTarget } from "../focusTarget.js";
import { useMediaQuery } from "../preview/layout.js";
import { ToolsInField } from "../richtext/toolsSlot.js";
import type { PreviewChannel, RegionRect } from "../preview/link.js";
import type { EditorTarget } from "../session.js";
import { useI18n } from "../../i18n/i18n.js";
import { UnfinishedContext, useUnfinishedIn } from "../unfinished.js";
import { fieldLabel, type FieldDef, type FieldOwner, type TypeDef } from "../../model/form.js";
import { isWithin, topOf } from "../../model/patch.js";
import { FieldDrawer } from "./FieldDrawer.js";
import { FieldPopover } from "./FieldPopover.js";
import { fieldWords, placeField, type PlacedField } from "./fieldPlace.js";

/** Whether a field opens from the bottom, and the page offers it on a tap: a phone, upright or on its side. */
export function useFieldDrawer(): boolean {
  const upright = useMediaQuery("(max-width: 759px)");
  const onItsSide = useMediaQuery("(max-height: 480px) and (pointer: coarse)");
  return upright || onItsSide;
}

/** The field open over the page. */
export interface OpenField {
  path: string;
  /** The region it was opened from (its own path, or that of a list item it was widened from), and where that is. */
  region: { path: string; locale: string; rect: RegionRect | null };
  /** It took the place of another one (no entrance). */
  switched?: boolean;
  /** Opened to decide between two texts, from the bar: a page without its region leaves it to the form. */
  decide?: boolean;
  /** The press on the page it was opened by, or pressed again: a new one puts the keyboard in the field, at `caret`. */
  press?: { caret: CaretPlace | undefined };
}

/** What the page around a surface asks of it. */
export interface SurfaceControl {
  /** Escape, pressed on the page. */
  escape: () => void;
  /** Whether the field may close, or another take its place. Where something typed isn't finished, it asks, and it may not. */
  mayLeave: () => boolean;
  /** Whether something typed isn't finished, for a question that is asked elsewhere. */
  unfinished: () => boolean;
  /** Puts the keyboard in the field. */
  focus: () => void;
}

export interface FieldSurfaceProps {
  open: OpenField;
  type: TypeDef;
  target: EditorTarget;
  channel: PreviewChannel;
  /** Why nothing in the entry can be changed, in words; null when it can, or when `notice` says it. */
  why: string | null;
  /** Who has the lease, and what became of the person's words; null while it is theirs. */
  notice?: ReactNode;
  control: Ref<SurfaceControl>;
  /** The whole list or object around it. */
  onWiden: (path: string) => void;
  /** The field among all the entry's fields. */
  onFields: () => void;
  onClose: () => void;
  /** Done, `changed` when the person changed something in it since it opened. */
  onDone: (path: string, changed: boolean) => void;
  /** Why Done didn't do what it says; null when nothing went wrong. */
  problem: unknown;
}

/** What each surface draws: the parts are the same, their arrangement is its own. */
export interface SurfaceParts {
  root: RefObject<HTMLDivElement | null>;
  titleId: string;
  title: string;
  /** Widen to the list, above the title. */
  crumb: ReactNode;
  /** All fields. */
  fields: ReactNode;
  rows: ReactNode;
  /** The question Escape asks, in place of the buttons; null when it isn't asked. */
  question: ReactNode;
  /** How it is saving, said politely. */
  saving: ReactNode;
  undo: (() => void) | null;
  done: () => void;
  /** Formatted text, lists: an editor that takes the room it can get. */
  wide: boolean;
}

const WIDE: ReadonlySet<string> = new Set(["richText", "components", "objects", "component", "object", "json"]);

/**
 * Focuses the field once its editor is drawn (its code may still be loading), unless the person is in it already: at the
 * place they clicked on the page, or where the browser puts the caret. What is typed before then goes in with it.
 */
function focusField(root: HTMLElement, caret?: CaretPlace): (() => void) | undefined {
  let typed = "";
  let timer: ReturnType<typeof setTimeout> | undefined;
  const onKey = (event: globalThis.KeyboardEvent) => {
    if (event.target !== root || event.key.length !== 1 || event.ctrlKey || event.metaKey || event.altKey || event.isComposing) return;
    event.preventDefault();
    typed += event.key;
  };
  const stop = () => {
    clearTimeout(timer);
    root.removeEventListener("keydown", onKey, true);
  };
  const look = (tries: number) => {
    const row = root.querySelector<HTMLElement>("[data-surface-rows] .form-field");
    const loading = row?.dataset["kind"] === "richText" && row.querySelector(".ProseMirror") === null && tries < 40;
    if (row && !loading) {
      stop();
      const target = focusTarget(row);
      if (caret || !row.contains(document.activeElement)) target.focus({ preventScroll: true });
      if (caret) putCaret(target, caret);
      typeInto(target, typed);
      return;
    }
    if (tries >= 40) return stop();
    timer = setTimeout(() => {
      const at = document.activeElement;
      if (at === null || at === document.body || at === root || !root.contains(at)) look(tries + 1);
      else stop();
    }, 50);
  };
  root.addEventListener("keydown", onKey, true);
  look(0);
  // The keyboard is the page's until something here takes it.
  if (timer !== undefined && !root.contains(document.activeElement)) root.focus({ preventScroll: true });
  return stop;
}

export function FieldSurface({ open, type, target, channel, why, notice = null, control, onWiden, onFields, onClose, onDone, problem }: FieldSurfaceProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const form = useForm();
  const { session } = form;
  const { path } = open;
  const { entry } = target;
  const root = useRef<HTMLDivElement>(null);
  const placed = placeField(form.model, type, form, path, fieldWords(form.model, t));

  // What Undo changes takes back is the session's to say, from here until the field closes (widened, it goes on). The slug
  // a title writes as it is typed is part of the change.
  const slug = path === type.titleField ? type.fields.find((f) => f.kind === "slug")?.key : undefined;
  useLayoutEffect(() => session.trackUndo(slug === undefined ? [path] : [path, slug]), [session, path, slug]);
  useLayoutEffect(() => () => session.trackUndo(null), [session]);
  // Inside a field that can't be written nothing can be, as in the form; what the form says beside that field is said here.
  const whyInside = placed?.inside.map((r) => whyReadOnly(r.field, r.depth === 0, form.readOnlyFields, t)).find((w) => w !== null) ?? null;
  const claimed = form.claims.has(topOf(path));
  const locked = form.readOnly || whyInside !== null;
  const readOnly = locked || claimed;
  const changed = !readOnly && session.canUndo;
  const typed = useRef(false);
  // What a list says as it changes (an item moved, added, removed) is said here: a dialog hides the editor's own announcer.
  const [said, setSaid] = useState("");
  const ctx = useMemo((): FormContextValue => {
    const own = (write: () => void) => {
      typed.current = true;
      write();
    };
    // (Its rows see for themselves that the field is someone else's, and say so.)
    return { ...form, readOnly: locked, announce: setSaid, set: (at, value, unset) => own(() => form.set(at, value, unset)), op: (op) => own(() => form.op(op)), reorder: (op, done) => own(() => form.reorder(op, done)) };
  }, [form, locked]);
  // An editor may hold text of its own (JSON that doesn't parse, an address): after Undo each starts from the value again.
  const [undone, setUndone] = useState(0);
  const undo = () => {
    setUndone((n) => n + 1);
    if (session.canUndoRemoval) {
      // A matched-list removal goes back through the same path as the editor's toast: only that removal, with the versions the result names.
      void session.undoRemoval();
      return;
    }
    for (const w of session.undo()) {
      // The page followed the typing: it follows back too.
      if (w.kind === "set" && (typeof w.value === "string" || w.value === null)) form.syncPage?.(w.path, w.value ?? "");
    }
    void session.flush();
  };

  // What is typed and isn't a value yet (a number's "12x", a tag not added), which closing would lose.
  const { add: addUnfinished, any: isUnfinished } = useUnfinishedIn(() => root.current);

  // Escape: closes when nothing was changed, else asks; again, the person goes on editing. Done, and every other way out,
  // asks only over what isn't finished.
  const [asking, setAsking] = useState<"changes" | "unfinished" | null>(null);
  const askedFrom = useRef<Element | null>(null);
  const close = useCallback(() => {
    void session.flush();
    onClose();
  }, [session, onClose]);
  const ask = (about: "changes" | "unfinished") => {
    if (asking === null) askedFrom.current = document.activeElement;
    setAsking(about);
  };
  const mayLeave = () => {
    if (!isUnfinished()) return true;
    ask("unfinished");
    return false;
  };
  const leave = (go: () => void) => () => {
    if (mayLeave()) go();
  };
  const goOn = () => {
    setAsking(null);
    const from = askedFrom.current;
    if (from instanceof HTMLElement && from.isConnected && root.current?.contains(from)) from.focus();
    else if (root.current) focusField(root.current);
  };
  const escape = () => {
    if (asking) goOn();
    else if (!mayLeave()) return;
    else if (changed) ask("changes");
    else close();
  };
  useImperativeHandle(control, () => ({ escape, mayLeave, unfinished: isUnfinished, focus: () => root.current !== null && void focusField(root.current) }));
  // The menu's marker is gone by the time the event bubbles (the menu closed in the meantime), so read it on the way
  // down, as WriteDocument does.
  const menuEscape = useRef<Element | null>(null);
  const onKeyDownCapture = (event: KeyboardEvent) => {
    if (event.key !== "Escape") return;
    const at = event.target instanceof Element ? event.target : null;
    menuEscape.current = at !== null ? at.closest("[data-slash-open]") : null;
  };
  const onKeyDown = (event: KeyboardEvent) => {
    const at = event.target as HTMLElement;
    // Something inside that is open takes Escape first: a menu or picker (drawn outside the surface), a list of
    // suggestions, the formatting toolbar, a composition. The formatted text itself has no use for it, though its editor
    // always prevents the browser's.
    const menuTook = event.key === "Escape" && menuEscape.current !== null;
    if (event.key === "Escape") menuEscape.current = null;
    const taken = event.defaultPrevented && !at.matches(".ProseMirror");
    if (event.key !== "Escape" || taken || menuTook || event.nativeEvent.isComposing || !root.current?.contains(at) || at.matches("[role=combobox][aria-expanded=true]")) {
      if (event.key !== "Escape" && event.key !== "Tab") typed.current = true;
      return;
    }
    event.preventDefault();
    event.stopPropagation();
    escape();
  };

  // The region stays outlined on the page, which says where it is as it moves.
  const { path: regionPath, locale: regionLocale } = open.region;
  const { press } = open;
  useEffect(() => {
    // Opened first: the page doesn't scroll to a region that shows, which would move it under its field.
    channel.opened({ entry, locale: regionLocale, path: regionPath });
    channel.highlight({ entry, path: regionPath });
    return () => {
      channel.opened(null);
      channel.highlight({ entry: null });
    };
  }, [channel, entry, regionLocale, regionPath]);
  useEffect(() => () => void session.flush(), [session]);

  // What it shows went (an item someone removed): nothing to edit.
  const gone = placed === null;
  useEffect(() => {
    if (gone) close();
  }, [gone, close]);

  const drawer = useFieldDrawer();
  const [noRoom, setNoRoom] = useState(false);
  const kind = drawer ? "drawer" : noRoom ? "dialog" : "popover";
  const settled = useRef(kind);
  if (!typed.current) settled.current = kind;
  const surface = settled.current;
  const onNoRoom = useCallback(() => {
    if (!typed.current) setNoRoom(true);
  }, []);
  // The focus: the field, or the surface itself where nothing can be changed and on a phone (its keyboard would cover the
  // page before the person has seen what opened).
  const [first] = useState(readOnly);
  useEffect(() => {
    const el = root.current;
    if (!el) return;
    // Widened to the list: the item it was opened from is the one in view.
    if (regionPath !== path) {
      const at = [...el.querySelectorAll<HTMLElement>("[data-item-path]")].filter((i) => isWithin(regionPath, i.dataset["itemPath"] ?? "")).at(-1);
      at?.scrollIntoView?.({ block: "nearest" });
    }
    if (surface === "drawer" || first) {
      el.focus({ preventScroll: true });
      return;
    }
    return focusField(el, press?.caret);
  }, [surface, first, path, regionPath, press]);

  if (placed === null) return null;
  const titleId = "field-surface-title";
  const undoWords = session.undoLostIn.length > 0 ? t("matched.undoNotRestored", { languages: i18n.list(session.undoLostIn.map((locale) => i18n.languageName(locale))) }) : null;
  const parts: SurfaceParts = {
    root,
    titleId,
    title: placed.label,
    crumb: placed.around ? <Crumb around={placed.around} onWiden={(at) => leave(() => onWiden(at))()} /> : null,
    fields: <Button size="sm" variant="quiet" icon="list" className="field-surface-fields" aria-label={t("drawer.fields")} onPress={leave(onFields)} data-testid="field-surface-fields" />,
    rows: (
      <UnfinishedContext.Provider value={addUnfinished}>
        {problem === null ? null : <ProblemNotice error={problem} />}
        {notice}
        {/* (A top field's own row says it.) */}
        {claimed && path !== topOf(path) && !form.readOnly ? <ClaimNote field={topOf(path)} /> : null}
        {undoWords ? (
          <p className="field-hint matched-undo-texts" role="status" data-testid="matched-undo-texts">
            {undoWords}
          </p>
        ) : null}
        <Rows
          key={undone}
          ctx={ctx}
          placed={placed}
          why={why ?? whyInside}
          onTouch={() => (typed.current = true)}
          onFocus={() => {
            if (asking) setAsking(null);
          }}
        />
      </UnfinishedContext.Provider>
    ),
    question: asking ? (
      <Question
        about={asking}
        onKeep={close}
        onUndo={
          changed
            ? () => {
                undo();
                onClose();
              }
            : null
        }
        onGoOn={goOn}
      />
    ) : null,
    saving: <Saving state={changed ? session.state : null} said={said} />,
    undo: changed
      ? () => {
          undo();
          // Its button goes with the change: the focus stays in the surface.
          root.current?.focus({ preventScroll: true });
        }
      : null,
    done: leave(() => onDone(path, changed)),
    wide: placed.rows.some((r) => WIDE.has(r.field.kind)),
  };
  return (
    <InFieldSurfaceContext.Provider value={true}>
      <div className="field-surface-scope" onKeyDownCapture={onKeyDownCapture} onKeyDown={onKeyDown}>
        {/* Beside the popover the strip over the bar is in reach; the other two cover it. */}
        <ToolsInField when={surface !== "popover"}>
          {surface === "drawer" ? (
            <FieldDrawer {...parts} switched={open.switched === true} />
          ) : surface === "dialog" ? (
            <FieldDialog {...parts} />
          ) : (
            <FieldPopover {...parts} rect={open.region.rect} channel={channel} onNoRoom={onNoRoom} />
          )}
        </ToolsInField>
      </div>
    </InFieldSurfaceContext.Provider>
  );
}

/** The form's rows for what is open. */
function Rows({ ctx, placed, why, onTouch, onFocus }: { ctx: FormContextValue; placed: PlacedField; why: string | null; onTouch: () => void; onFocus: () => void }) {
  // An item's fields are here without its card: its own problems are above them, and read as the focus enters them.
  const problems = placed.item ? ctx.warningsAt(placed.path) : [];
  const rows = (
    <div className="form-fields">
      {placed.rows.map((r) => (
        <div key={r.path}>{ctx.renderField(r.field, r.owner, r.path, { depth: r.depth })}</div>
      ))}
    </div>
  );
  return (
    <FormContext.Provider value={ctx}>
      <RowIds.Provider value="s">
        <div className="field-surface-rows editor-form" data-surface-rows="" data-one={placed.item ? undefined : ""} onPointerDown={onTouch} onFocus={onFocus}>
          {why !== null ? (
            <p className="field-surface-why" data-testid="field-surface-why">
              <Icon name="lock" />
              {why}
            </p>
          ) : null}
          {placed.item ? (
            // Always here for an item, so a problem that comes while the person types never makes its fields anew.
            <div className="field-surface-item" role="group" aria-label={placed.label} aria-describedby={problems.length > 0 ? "field-surface-problems" : undefined}>
              <FieldProblems id="field-surface-problems" problems={problems} />
              {rows}
            </div>
          ) : (
            rows
          )}
        </div>
      </RowIds.Provider>
    </FormContext.Provider>
  );
}

function Crumb({ around, onWiden }: { around: { path: string; label: string }; onWiden: (path: string) => void }) {
  const { t } = useI18n();
  return (
    <button type="button" className="field-surface-crumb" onClick={() => onWiden(around.path)} data-testid="field-surface-widen">
      <Icon name="arrowLeft" />
      {t("surface.all", { list: around.label })}
    </button>
  );
}

function Saving({ state, said }: { state: "saving" | "saved" | "unsaved" | "attention" | null; said: string }) {
  const { t } = useI18n();
  const trouble = state === "unsaved" || state === "attention";
  return (
    <span className={`field-surface-saving${trouble ? " field-surface-trouble" : ""}`}>
      <span role="status" data-testid="field-surface-saving">
        {state === null ? "" : t(`editor.save.${state}`)}
      </span>
      <span className="visually-hidden" role="status">
        {said}
      </span>
    </span>
  );
}

/**
 * What closing asks, in place of the surface's buttons: after Escape with changes (they are in the draft already), and over
 * something typed that isn't finished (it isn't, so going on is the first answer). `onUndo` is null with nothing to undo.
 */
export function Question({ about, onKeep, onUndo, onGoOn }: { about: "changes" | "unfinished"; onKeep: () => void; onUndo: (() => void) | null; onGoOn: () => void }) {
  const { t } = useI18n();
  const first = useRef<HTMLButtonElement>(null);
  useEffect(() => first.current?.focus(), [about]);
  const unfinished = about === "unfinished";
  const goOn = (
    <Button ref={unfinished ? first : null} size="sm" variant={unfinished ? "primary" : "quiet"} onPress={onGoOn} data-testid="field-surface-go-on">
      {t("surface.goOn")}
    </Button>
  );
  return (
    <div className="field-surface-question" role="group" aria-labelledby="field-surface-question" data-testid="field-surface-question">
      <p id="field-surface-question">{t(unfinished ? "surface.unfinished" : "surface.ask")}</p>
      <div className="field-surface-answers">
        {unfinished ? goOn : null}
        <Button ref={unfinished ? null : first} size="sm" variant={unfinished ? "secondary" : "primary"} onPress={onKeep} data-testid="field-surface-keep">
          {t(unfinished ? "surface.without" : "surface.keep")}
        </Button>
        {onUndo ? (
          <Button size="sm" onPress={onUndo} data-testid="field-surface-undo-close">
            {t("surface.undo")}
          </Button>
        ) : null}
        {unfinished ? null : goOn}
      </div>
    </div>
  );
}

/** The buttons under the rows of a popover or a dialog (or the question). */
export function SurfaceFoot({ question, saving, undo, done }: Pick<SurfaceParts, "question" | "saving" | "undo" | "done">) {
  const { t } = useI18n();
  if (question) return <div className="field-surface-foot">{question}</div>;
  return (
    <div className="field-surface-foot">
      {saving}
      {undo ? (
        <Button size="sm" variant="quiet" onPress={undo} data-testid="field-surface-undo">
          {t("surface.undo")}
        </Button>
      ) : null}
      <Button size="sm" variant="primary" onPress={done} data-testid="field-surface-done">
        {t("surface.done")}
      </Button>
    </div>
  );
}

/** Where a popover would cover its region: a modal dialog (a press outside it is Done). */
function FieldDialog({ root, title, crumb, fields, rows, question, saving, undo, done, wide }: SurfaceParts) {
  return (
    <ModalOverlay className="modal-overlay" isOpen isDismissable isKeyboardDismissDisabled onOpenChange={(isOpen) => (isOpen ? undefined : done())}>
      <Modal className={`modal field-dialog${wide ? " field-dialog-wide" : ""}`}>
        <Dialog className="field-dialog-content" data-testid="field-surface" data-surface="dialog">
          <div ref={root} className="field-surface" tabIndex={-1}>
            <header className="field-surface-head">
              <div className="field-surface-name">
                {crumb}
                <Heading slot="title" className="field-surface-title">
                  {title}
                </Heading>
              </div>
              {fields}
            </header>
            <div className="field-surface-body">{rows}</div>
            <SurfaceFoot question={question} saving={saving} undo={undo} done={done} />
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
