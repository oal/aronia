// The generated form (docs/spec/13-admin.md#the-form): a type's fields in sections by group, each field a row with its
// label and description from the manifest in the UI language, its hints (required, constraints, shared by every
// locale), the core's problems on it, a conflict when someone else changed it, and its editor from the registry.
import { memo, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { Button } from "../components/ui.js";
import { Icon } from "../components/icons.js";
import { useI18n, type I18n } from "../i18n/i18n.js";
import { canonical, isObject } from "../model/diff.js";
import { emptyValue, fieldDescription, fieldLabel, fieldPlaceholder, fieldShown, groupLabel, isTargetlessReference, sections, type FieldDef, type FieldOwner } from "../model/form.js";
import { fieldVisibilityLabel } from "../model/visibility.js";
import { bothOf, getAt, isWithin, same as alike, sidesOf, topOf, type Held } from "../model/patch.js";
import { isEmptyValue, isInvariantPath, otherValueFor } from "../model/matched.js";
import { FormContext, RowIds, sameFieldOwner, sameFormShared, useForm, useFormValueAt, useShownTargetless, type FormContextValue } from "./context.js";
import { ConflictReferences, JsonReadOnly, ValuePreview } from "./fields.js";
import { rightsFor, writes } from "../model/rights.js";
import { mayRun, useAccess, useAdminClient } from "../app.js";
import { actorName } from "../model/review.js";
import { FieldProblems } from "./FieldProblems.js";
import { ClaimNote } from "./ClaimNote.js";
import { holderName } from "./lease.js";
import { MarkerBox } from "./markers.js";
import { ProblemNotice } from "../components/Problem.js";
import { LEASED } from "./session.js";
import { keepLineOver } from "./keepLine.js";
import { useChoice } from "./useChoice.js";
import type { Choice } from "./session.js";
import { errorText } from "../api.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { useExtensionRevision } from "../extensions/loader.js";
import { ExtensionDrawnContext } from "../extensions/ExtensionFieldEditor.js";
import type { FieldName } from "../model/problems.js";
import type { Appearance } from "./registry.js";

/** Kinds whose fields show on their own rows (translation mode shows the other locale beside those, not the whole). */
const CONTAINERS = new Set(["component", "components", "object", "objects"]);

/** A DOM id for a path (`sections[k:7Hq2].headline` → `f-sections-k-7Hq2-headline`). */
export function idFor(path: string, start = "f"): string {
  return `${start}-${path.replace(/[^A-Za-z0-9_-]+/g, "-").replace(/-+$/, "")}`;
}

/**
 * Why a field is read-only whoever has the entry open, in words: by the model, or (a top field) for want of a permission; null
 * when it isn't. Nothing inside such a field can be written either.
 */
export function whyReadOnly(field: FieldDef, isTop: boolean, readOnlyFields: ReadonlySet<string>, t: I18n["t"]): string | null {
  if (field.computed) return t("form.computed");
  if (field.retired) return t("form.retired");
  if (isTop && readOnlyFields.has(field.key)) return t("form.noPermission");
  return field.readOnly ? t("form.readOnly") : null;
}

/** The constraint hints a field shows (hints only: the core decides). */
export function hintsFor(field: FieldDef, i18n: Pick<I18n, "t" | "number">): string[] {
  const { t } = i18n;
  const c = field.constraints;
  const out: string[] = [];
  if (c.minLength !== undefined && c.maxLength !== undefined) out.push(t("form.hint.lengthBetween", { min: c.minLength, max: c.maxLength }));
  else if (c.maxLength !== undefined) out.push(t("form.hint.maxLength", { count: c.maxLength }));
  else if (c.minLength !== undefined) out.push(t("form.hint.minLength", { count: c.minLength }));
  if (c.min !== undefined && c.max !== undefined) out.push(t("form.hint.between", { min: i18n.number(c.min), max: i18n.number(c.max) }));
  else if (c.min !== undefined) out.push(t("form.hint.min", { min: i18n.number(c.min) }));
  else if (c.max !== undefined) out.push(t("form.hint.max", { max: i18n.number(c.max) }));
  if (c.maxItems !== undefined) out.push(t("form.hint.maxItems", { count: c.maxItems }));
  if (c.unique) out.push(t("form.hint.unique"));
  if (field.format === "email") out.push(t("form.hint.email"));
  if (field.format === "url") out.push(t("form.hint.url"));
  if (field.format === "color") out.push(t("form.hint.color"));
  return out;
}

export interface FieldRowProps {
  field: FieldDef;
  owner: FieldOwner;
  path: string;
  depth?: number;
  appearance?: Appearance;
  quiet?: boolean;
}

/**
 * One field: its label, hints, editor, problems and any conflict. Write mode lays the same row out by its `appearance`
 * (docs/spec/13-admin.md#write-mode): the label kept for assistive technology only on the title, the subtitle and a place
 * written in the flow before the first long one (`quiet`), the hints made quiet; everything else is the form's row.
 * A row renders again only when its own value or something the form shares that it shows changes, so one key press
 * renders one row (docs/spec/13-admin.md#the-form).
 */
export function FieldRow(props: FieldRowProps) {
  const ctx = useForm();
  const { lang } = useI18n();
  const value = useFormValueAt(props.path);
  return <MemoFieldRow {...props} depth={props.depth ?? 0} quiet={props.quiet ?? false} lang={lang} ctx={ctx} value={value} />;
}

interface MemoFieldRowProps extends FieldRowProps {
  depth: number;
  quiet: boolean;
  lang: string;
  ctx: FormContextValue;
  value: JsonValue | undefined;
}

function sameFieldRow(a: MemoFieldRowProps, b: MemoFieldRowProps): boolean {
  return (
    a.field === b.field &&
    sameFieldOwner(a.owner, b.owner) &&
    a.path === b.path &&
    a.depth === b.depth &&
    a.appearance === b.appearance &&
    a.quiet === b.quiet &&
    a.lang === b.lang &&
    Object.is(a.value, b.value) &&
    sameFormShared(a.ctx, b.ctx)
  );
}

const MemoFieldRow = memo(function FieldRowView({ field, owner, path, depth, appearance, quiet, ctx, value: raw }: MemoFieldRowProps) {
  const i18n = useI18n();
  const { t } = i18n;
  // An extension's editor is chosen asynchronously: re-read the registry when its load state changes (its labelling).
  useExtensionRevision(field.editor !== null);
  const [extensionDrawn, setExtensionDrawn] = useState(false);
  const registered = ctx.registry.find(field);
  const label = fieldLabel(ctx.model, owner, field, builtInLabel(t));
  const description = fieldDescription(ctx.model, owner, field);
  const placeholder = fieldPlaceholder(ctx.model, owner, field);
  // The title and the subtitle carry no visible label, description or hints (their size says what they are); the
  // head's badges (changed, shared, visibility, why it's read-only) stay in sight.
  const unlabelled = quiet || appearance === "title" || appearance === "lede";
  // In a chip's popover the popover's heading names the field.
  const labelHidden = unlabelled || appearance === "chip";
  const value = raw ?? emptyValue(field);
  const isTop = depth === 0 && path === field.key;
  const inMatched = ctx.isMatchedList(path) && path !== topOf(path);
  const invariant = inMatched && isInvariantPath(ctx.model, ctx.model.types.get(ctx.entryType), ctx.session.values, path);
  const limitedInvariant = inMatched && invariant && ctx.localized && !ctx.mayChangeItems;
  const why =
    whyReadOnly(field, isTop, ctx.readOnlyFields, t) ??
    (limitedInvariant ? t("matched.invariantLimited") : null) ??
    (registered === undefined ? t("form.noEditor") : null);
  // Someone else has the field this is, or is in; the field a person is writing in takes text until they leave it.
  const adminClient = useAdminClient();
  const holder = ctx.claims.get(topOf(path))?.holder ?? null;
  const claimed = holder !== null;
  const readOnly = ((ctx.readOnly || claimed) && !(ctx.goesOn !== null && isWithin(path, ctx.goesOn))) || why !== null;
  // A new item of a matched list is empty in this language: what another language wrote stands beside it as a hint.
  const matched = inMatched && !invariant && !CONTAINERS.has(field.kind);
  const other = matched && ctx.translation === null && isEmptyValue(value) ? otherValueFor(ctx.otherValues, ctx.otherLanguages, path, (fields, at) => getAt(fields, at, ctx.session.buffer.shape)) : null;
  const warnings = ctx.warningsAt(path);
  const conflict = ctx.conflictAt(path);
  // (What waits for whoever has the field is the note's to say.)
  const held = ctx.heldAt(path).filter((h) => !claimed || h.refusal.reason !== LEASED);
  const marker = isTop ? ctx.markerAt(field.key) : undefined;
  const translated = ctx.translation !== null && ctx.isLocalized(path) && !field.computed;
  const beside = translated && (!CONTAINERS.has(field.kind) || extensionDrawn);
  // An extension's object shows its aside only while the extension draws it. The editor keeps its place in the tree
  // either way: moved to another parent it would mount again and forget that it had failed.
  const paired = translated && (!CONTAINERS.has(field.kind) || field.editor !== null);
  const hints = hintsFor(field, i18n);
  const id = idFor(path, useContext(RowIds));
  const labelId = `${id}-label`;
  const descId = description ? `${id}-desc` : null;
  const hintId = hints.length > 0 ? `${id}-hint` : null;
  const warnId = warnings.length > 0 ? `${id}-problems` : null;
  const heldId = held.length > 0 ? `${id}-refused` : null;
  const required = field.required && !readOnly;
  const shared = isTop && ctx.localized && !field.localized;
  const sharedHint = shared && ctx.sharedHint && !readOnly;
  // The asterisk and the globe are hidden from screen readers; these say the same in the field's description.
  const reqId = required ? `${id}-required` : null;
  const sharedId = shared ? `${id}-shared` : null;
  // Who reads the field on the site (M20-D): only an entry type's own fields have a visibility.
  const visibility = isTop && field.visibility ? fieldVisibilityLabel(field.visibility, ctx.model, i18n) : null;
  const visibilityId = visibility ? `${id}-visibility` : null;
  const otherId = other !== null ? `${id}-from` : null;
  const claimId = isTop && claimed && !ctx.readOnly ? `${id}-claim` : null;
  const describedBy = [claimId, reqId, sharedId, visibilityId, otherId, descId, hintId, warnId, heldId].filter(Boolean).join(" ") || undefined;
  const group = (registered?.labelling ?? "input") === "group";
  const Editor = registered?.component ?? JsonReadOnly;
  // The page follows the form back too: a value from elsewhere (a held change discarded) patches the page only where an
  // earlier patch left it showing another value (M17-B's finding: the page never keeps a value that wasn't saved).
  // A field with its own editor is never patched onto the page: the extension's editor holds the value whole.
  const patchable = registered?.patches === true && !field.format && field.editor === null;
  const shownText = typeof value === "string" ? value : "";
  const { syncPage } = ctx;
  useEffect(() => {
    if (patchable) syncPage?.(path, shownText);
  }, [patchable, syncPage, path, shownText]);
  // What is inside a field that can't be written can't be either: its rows say so, and mark nothing as required.
  const around = useMemo(() => (holder !== null && !ctx.readOnly ? { ...ctx, readOnly: true, takenBy: holderName(holder, t, adminClient) } : ctx), [ctx, holder, t, adminClient]);
  const inside = useMemo(() => (readOnly === around.readOnly ? around : { ...around, readOnly }), [around, readOnly]);
  const control = (
    <Editor
      field={field}
      owner={owner}
      path={path}
      value={value}
      id={id}
      describedBy={describedBy}
      label={label}
      placeholder={placeholder}
      {...(appearance ? { appearance } : {})}
      readOnly={readOnly}
      invalid={warnings.length > 0 || held.length > 0}
      onChange={(next: JsonValue) => {
        // Plain text the page shows as it is follows on the page as the editor types (M17-B): before the write, from
        // the value the field showed.
        if (patchable && (typeof next === "string" || next === null)) ctx.patchPage?.(path, shownText, next ?? "");
        if (next === null && !field.nullable) ctx.set(path, emptyValue(field), true);
        else ctx.set(path, next);
      }}
      onBlur={() => ctx.flush()}
    />
  );
  const editor = (
    <ExtensionDrawnContext.Provider value={setExtensionDrawn}>
      {CONTAINERS.has(field.kind) ? <FormContext.Provider value={inside}>{control}</FormContext.Provider> : control}
    </ExtensionDrawnContext.Provider>
  );
  const row = (
    <div
      className={`form-field${warnings.length > 0 || held.length > 0 ? " form-field-invalid" : ""}${conflict ? " form-field-conflict" : ""}${appearance ? ` form-field-${appearance}` : ""}${unlabelled ? " form-field-unlabelled" : ""}`}
      data-path={path}
      data-appearance={appearance}
      data-kind={field.kind}
      data-on-page={ctx.onPage === path ? "" : undefined}
    >
      <div className="form-field-head">
        {group ? (
          <span className={`field-label${labelHidden ? " visually-hidden" : ""}`} id={labelId}>
            {label}
          </span>
        ) : (
          <label className={`field-label${labelHidden ? " visually-hidden" : ""}`} id={labelId} htmlFor={id}>
            {label}
          </label>
        )}
        {required && !labelHidden ? <RequiredMark /> : null}
        {reqId ? (
          <span className="visually-hidden" id={reqId}>
            {t("form.required")}
          </span>
        ) : null}
        {isTop && ctx.changed?.fields.has(field.key) ? (
          <span className="field-changed" data-testid="field-changed">
            {t("form.changedIn", { name: ctx.changed.name })}
          </span>
        ) : null}
        {shared ? (
          // The short words show where the head has room for them on its one line (styles.css); the full sentence is
          // the globe's title and the field's description.
          <span className="field-shared" title={ctx.sharedHint ? t("form.sharedChange") : t("form.shared")} data-testid="field-shared">
            <Icon name="globe" />
            {sharedHint ? (
              <span className="field-shared-text" aria-hidden="true">
                {t("form.shared")}
              </span>
            ) : null}
            <span className="visually-hidden" id={sharedId ?? undefined}>
              {ctx.sharedHint ? t("form.sharedChange") : t("form.shared")}
            </span>
          </span>
        ) : null}
        {visibility ? (
          <span className="field-visibility" id={visibilityId ?? undefined} title={t("visibility.field.title")} data-testid="field-visibility">
            <Icon name="lock" />
            {visibility}
          </span>
        ) : null}
        {why && (!ctx.readOnly || limitedInvariant) ? <span className="field-readonly">{why}</span> : null}
        {ctx.onPage === path ? (
          <span className="field-on-page" data-testid="field-on-page">
            <Icon name="preview" />
            {t("preview.edit.row")}
          </span>
        ) : null}
      </div>
      {description ? (
        <p className={`field-description${unlabelled ? " visually-hidden" : ""}`} id={descId ?? undefined}>
          {description}
        </p>
      ) : null}
      {paired ? (
        <div className="translation-pair" data-alone={beside ? undefined : ""}>
          <div className="translation-here">{group ? (
            <div role="group" aria-labelledby={labelId} aria-describedby={describedBy} className="field-group">
              {editor}
            </div>
          ) : (
            editor
          )}</div>
          {beside ? <TranslationAside field={field} path={path} label={label} value={value} readOnly={readOnly} /> : null}
        </div>
      ) : group ? (
        <div role="group" aria-labelledby={labelId} aria-describedby={describedBy} className="field-group">
          {editor}
        </div>
      ) : (
        editor
      )}
      {other !== null && otherId ? (
        <div className="field-hint matched-hint" id={otherId} data-testid="matched-hint" data-from={other.locale}>
          <span className="matched-hint-label">{t("matched.from", { language: i18n.languageName(other.locale) })}</span>{" "}
          <span className="matched-hint-value" lang={other.locale}>
            <ValuePreview field={field} value={other.value} />
          </span>
        </div>
      ) : null}
      {hints.length > 0 ? (
        <p className={`field-hint${unlabelled ? " visually-hidden" : ""}`} id={hintId ?? undefined}>
          {hints.join(" · ")}
        </p>
      ) : null}
      <FieldProblems id={warnId ?? undefined} problems={warnings} />
      {held.length > 0 ? <RefusedBox id={heldId ?? undefined} path={path} held={held} label={{ key: field.key, label }} /> : null}
      {conflict ? <ConflictBox path={path} field={field} /> : null}
      {claimId ? <FormContext.Provider value={ctx}><ClaimNote field={field.key} id={claimId} /></FormContext.Provider> : null}
      {marker ? <MarkerBox marker={marker} field={field} label={label} /> : null}
    </div>
  );
  // Always around it: a row that is taken out and drawn again would lose the focus.
  return <FormContext.Provider value={around}>{row}</FormContext.Provider>;
}, sameFieldRow);

/** A required field's asterisk; the legend above the form explains it, and the field's description says it aloud. */
function RequiredMark() {
  return (
    <span className="field-required-mark" aria-hidden="true">
      *
    </span>
  );
}

/** One line above the form for the marks its fields use: the asterisk (required) and the globe (shared by all languages). */
function FormLegend({ fields }: { fields: readonly FieldDef[] }): ReactNode {
  const { t } = useI18n();
  const ctx = useForm();
  const anyRequired = !ctx.readOnly && fields.some((f) => f.required && fieldShown(f, f.key, ctx) && whyReadOnly(f, true, ctx.readOnlyFields, t) === null);
  const anyShared = ctx.localized && fields.some((f) => !f.localized && fieldShown(f, f.key, ctx));
  if (!anyRequired && !anyShared) return null;
  return (
    <p className="form-legend" aria-hidden="true">
      {anyRequired ? (
        <span>
          <span className="field-required-mark">*</span> {t("form.required")}
        </span>
      ) : null}
      {anyShared ? (
        <span>
          <Icon name="globe" /> {t("form.shared")}
        </span>
      ) : null}
    </p>
  );
}

/**
 * Translation mode's other locale beside a field: its value read-only (its draft in the layer, else published; an item
 * matched by its key) and Copy, which sets this locale's field to it as any edit does.
 */
function TranslationAside({ field, path, label, value, readOnly }: { field: FieldDef; path: string; label: string; value: JsonValue; readOnly: boolean }) {
  const { t } = useI18n();
  const ctx = useForm();
  const tr = ctx.translation!;
  const other = tr.valueAt(path);
  const same = other !== undefined && canonical(other) === canonical(value);
  // Nothing there to copy (an empty value would only clear this one).
  const blank = other === undefined || isEmptyValue(other);
  return (
    <div className="translation-aside" role="group" aria-label={`${tr.language}: ${label}`} data-testid="translation-aside" data-path={path} lang={tr.locale}>
      <span className="translation-locale">{tr.language}</span>
      <div className="translation-value">
        {tr.loading ? (
          <span className="muted">{t("translation.loading", { language: tr.language })}</span>
        ) : other === undefined ? (
          <span className="muted">{t("translation.missing", { language: tr.language })}</span>
        ) : blank ? (
          <span className="muted">{t("editor.empty")}</span>
        ) : (
          <ValuePreview field={field} value={other} />
        )}
      </div>
      {readOnly || blank || tr.loading ? null : same ? (
        <span className="translation-same muted">{t("translation.same")}</span>
      ) : isTargetlessReference(field) ? null : (
        <Button
          size="sm"
          variant="quiet"
          icon="copy"
          aria-label={t("translation.copyLabel", { language: tr.language, label })}
          onPress={() => {
            ctx.set(path, other);
            ctx.flush();
            ctx.announce(t("translation.copied", { label, language: tr.language }));
          }}
        >
          {t("translation.copy")}
        </Button>
      )}
    </div>
  );
}

/** "Not saved: {what the core said}" under a field whose change was refused; the typed value stays in the field. */
export function RefusedBox({ id, path, held, label = null }: { id: string | undefined; path: string; held: readonly Held[]; label?: FieldName | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  const messages = [...new Set(held.map((h) => errorText(h.refusal, i18n, label)))];
  return (
    <div className="refused" id={id} data-testid="field-refused" data-reason={held[0]?.refusal.reason ?? held[0]?.refusal.code}>
      <p className="refused-title">{t("refused.title")}</p>
      {messages.map((m) => (
        <p key={m} className="refused-message">
          {m}
        </p>
      ))}
      {ctx.readOnly ? null : (
        <div className="buttons">
          <Button size="sm" onPress={() => ctx.session.retryHeld(path)}>
            {t("refused.retry")}
          </Button>
          <Button size="sm" variant="quiet" onPress={() => ctx.session.discardHeld(path)}>
            {t("refused.discard")}
          </Button>
        </div>
      )}
    </div>
  );
}

/**
 * "Kari changed this while you were editing": an attention box with the two values side by side (stacked where the
 * column is narrow), each with its button and what that does, and for a text both, one after the other. Of a formatted text only
 * the part both changed is shown.
 */
export function ConflictBox({ path, field }: { path: string; field: FieldDef }) {
  const { t } = useI18n();
  const ctx = useForm();
  const conflict = ctx.conflictAt(path);
  const { busy, error, choose } = useChoice(ctx.session);
  const access = useAccess();
  const sides = useMemo(() => (conflict ? sidesOf(conflict) : null), [conflict]);
  const box = useRef<HTMLDivElement>(null);
  const beside = conflict?.stays === true;
  useEffect(() => (beside && box.current !== null ? keepLineOver(box.current) : undefined), [beside]);
  if (!conflict) return null;
  const same = canonical(conflict.mine) === canonical(conflict.theirs ?? null);
  const { mine, theirs } = sides?.contested ?? { mine: conflict.mine, theirs: conflict.theirs ?? null };
  const part = sides !== null && (!alike(mine, conflict.mine) || !alike(theirs, conflict.theirs));
  const empty = (value: JsonValue) => isObject(value) && Array.isArray(value["content"]) && value["content"].length === 0;
  const twice = sides ? !empty(mine) && !empty(theirs) : field.multiLine && bothOf(conflict) !== null;
  const button = (choice: Choice, label: string) => (
    <Button size="sm" isDisabled={busy} onPress={() => choose(path, choice)}>
      {label}
    </Button>
  );
  // Without the right to write nothing can be chosen, as what isn't chosen couldn't be kept in the history.
  const mayWrite = mayRun(access.data, "entries.update") && writes(rightsFor(access.data, ctx.session.sys.site, ctx.entryType, ctx.session.sys.rights));
  const readOnly = ctx.readOnly || !mayWrite;
  const keep = conflict.gone || readOnly ? null : button("mine", t("conflict.keepMine"));
  const take = !mayWrite && !conflict.gone ? null : button("theirs", conflict.gone ? t("conflict.dismiss") : t("conflict.takeTheirs"));
  return (
    <div ref={box} className="conflict" role="alert" data-testid="field-conflict" data-beside={beside ? "" : undefined}>
      <p className="conflict-q">
        <strong className="conflict-title">{conflict.elsewhere ? t("conflict.elsewhere") : conflict.by ? t("conflict.changedBy", { name: actorName(conflict.by, { t }) }) : t("conflict.changed")}</strong>{" "}
        {same || conflict.gone || readOnly ? null : t(part ? "conflict.pickPart" : "conflict.pick")}
      </p>
      {same ? (
        <div className="conflict-actions buttons">
          {keep}
          {take}
        </div>
      ) : (
        <ConflictReferences ctx={ctx} values={[conflict.mine, conflict.theirs ?? null]}>
          <div className="conflict-sides">
            <div className="conflict-side">
              <span className={`conflict-label${ctx.changeset ? " conflict-label-cs" : ""}`}>{t("conflict.yours")}</span>
              <div className="conflict-value">{sides && empty(mine) ? <TakenOut /> : <ValuePreview field={field} value={mine} />}</div>
              {keep}
              {keep ? <span className="conflict-does">{t("conflict.mineDoes")}</span> : null}
            </div>
            <div className="conflict-side">
              <span className="conflict-label">{t("conflict.theirs")}</span>
              <div className="conflict-value">{sides && empty(theirs) ? <TakenOut /> : <ValuePreview field={field} value={theirs} />}</div>
              {take}
              {conflict.gone || !take ? null : <span className="conflict-does">{t("conflict.theirsDoes")}</span>}
            </div>
          </div>
          {twice && !readOnly ? (
            <div className="conflict-more">
              {button("both", t("conflict.keepBoth"))}
              <span className="conflict-does">{t("conflict.bothDoes")}</span>
            </div>
          ) : null}
        </ConflictReferences>
      )}
      {readOnly && !conflict.gone ? <p className="conflict-more">{t(mayWrite ? "conflict.leased" : "conflict.mayNotWrite")}</p> : null}
      {conflict.typed && !conflict.gone && !readOnly ? (
        <div className="conflict-more" data-testid="conflict-typed">
          <p>{t("conflict.typed")}</p>
          {button("typed", t("conflict.keepTyped"))}
        </div>
      ) : null}
      {error ? (
        <div className="conflict-more">
          <p>{t("conflict.unkept")}</p>
          <ProblemNotice error={error} />
        </div>
      ) : null}
    </div>
  );
}

/** A side that took the text out. */
function TakenOut() {
  const { t } = useI18n();
  return <span className="muted">{t("conflict.takenOut")}</span>;
}

/** A type's form: its sections in order, each group with its heading. */
export function FormSections({ fields, owner }: { fields: readonly FieldDef[]; owner: FieldOwner }): ReactNode {
  const { t } = useI18n();
  const ctx = useForm();
  useShownTargetless(fields);
  const list = sections(fields, ctx);
  const grouped = list.some((s) => s.group !== null);
  const legend = <FormLegend key="legend" fields={fields} />;
  return [legend, ...list.map((section, i) => {
    const id = `section-${i}`;
    const title = section.group ? groupLabel(ctx.model, section.group) : grouped ? t("form.section.main") : null;
    return (
      <section key={section.group ?? "-"} className="card form-section" aria-labelledby={title ? id : undefined}>
        {title ? (
          <h2 id={id} className="form-section-title">
            {title}
          </h2>
        ) : null}
        <div className="form-fields">
          {section.fields.map((field) => (
            <FieldRow key={field.key} field={field} owner={owner} path={field.key} />
          ))}
        </div>
      </section>
    );
  })];
}
