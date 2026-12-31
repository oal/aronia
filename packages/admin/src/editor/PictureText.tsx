// A picture's text for people who can't see it, beside the picture where it is used (docs/spec/13-admin.md#field-editors). It
// is the picture's own `alt`, so it goes everywhere the picture is used, which a line says. A model that gives this use a
// text of its own has it beside the field, and that one comes first. The picture's entry has a session of its own in the
// form's layer (`ctx.saving`), so it is saved, tried again, claimed and asked about as the form's own fields are.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useId, useMemo, useState, useSyncExternalStore } from "react";
import { releaseLeaseOnExit } from "../api.js";
import { mayRun, useAccess, useApp } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, type FieldDef, type FieldOwner, type FormModel, type TypeDef } from "../model/form.js";
import { rightsFor, writes } from "../model/rights.js";
import { CheckboxField } from "../components/ui.js";
import { FormContext, useForm } from "./context.js";
import { FieldProblems } from "./FieldProblems.js";
import { ConflictBox, RefusedBox } from "./Form.js";
import { ClaimNote } from "./ClaimNote.js";
import { useFormHold } from "./claims.js";
import { LeaseNotice } from "./TakenOver.js";
import { LEASED, type Entry, type EditorTarget } from "./session.js";

/** The field of a picture's type that its text is in, as the core gives it to pages (`alt`). */
const ALT = "alt";

/** The field of a picture's type that marks it as only decoration. */
const DECORATIVE = "decorative";

/** The text field beside a picture's that is this use's own text for it: `alt`, `altText`, `heroAlt` or `heroAltText`. */
export function ownTextFor(model: FormModel, owner: FieldOwner, picture: FieldDef): FieldDef | null {
  const fields = ("type" in owner ? model.types.get(owner.type)?.fields : model.objects.get(owner.object)?.fields) ?? [];
  const key = picture.key.toLowerCase();
  const names = [`${key}alt`, `${key}alttext`, "alt", "alttext"];
  const found = fields.filter((f) => f.kind === "text" && !f.computed && !f.retired && names.includes(f.key.toLowerCase()));
  return found.sort((a, b) => names.indexOf(a.key.toLowerCase()) - names.indexOf(b.key.toLowerCase()))[0] ?? null;
}

export function PictureText({ picture, path, owner, field, readOnly }: { picture: Entry; path: string; owner: FieldOwner; field: FieldDef; readOnly: boolean }) {
  const type = useForm().model.types.get(picture.type);
  const def = type?.fields.find((f) => f.key === ALT && f.kind === "text");
  const decorativeDef = type?.fields.find((f) => f.key === DECORATIVE && f.kind === "boolean") ?? null;
  return type && def ? <PictureTextField picture={picture} path={path} owner={owner} field={field} type={type} def={def} decorativeDef={decorativeDef} readOnly={readOnly} /> : null;
}

function PictureTextField({ picture, path, owner, field, type, def, decorativeDef, readOnly }: { picture: Entry; path: string; owner: FieldOwner; field: FieldDef; type: TypeDef; def: FieldDef; decorativeDef: FieldDef | null; readOnly: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  const { api, session: auth } = useApp();
  const access = useAccess().data;
  const client = useQueryClient();
  const id = useId();
  const [form] = useState(() => ctx.saving.picture(picture, type, path));
  const { session } = form;
  useSyncExternalStore(session.subscribe, session.getVersion, session.getVersion);
  // Read again elsewhere: what isn't saved here is kept on it.
  useEffect(() => session.refreshed(picture), [session, picture]);
  // Written: what else shows the picture reads it again.
  const { savedAt } = session;
  const title = session.sys.title;
  const { titles } = ctx;
  useEffect(() => {
    if (savedAt === null) return;
    titles.remember(picture.id, { title, type: picture.type, url: null });
    void client.invalidateQueries({ queryKey: ["asset-file", picture.id] });
  }, [savedAt, title, titles, client, picture.id, picture.type]);

  // Without the open language its status is that of something never published: its drafts say whether anything waits.
  const { missing } = session;
  const drafts = useQuery({
    queryKey: ["asset-file", picture.id, "drafts", picture.sys.updatedAt],
    enabled: missing && ctx.changeset === null && mayRun(access, "drafts.list"),
    queryFn: async () => (await api.call("drafts.list", { entry: picture.id })).items.some((d) => d.changeset === null && d.changedFields.length > 0),
  });
  const waits = missing && drafts.data === true;
  const { saving } = ctx;
  useEffect(() => saving.pictureWaits(form, waits), [saving, form, waits]);

  // Its text is claimed as somebody changes it, as an entry's fields are.
  const [entered, setEntered] = useState(false);
  const mayWrite = !readOnly && mayRun(access, "entries.update") && writes(rightsFor(access, session.sys.site, picture.type, session.sys.rights));
  const release = useCallback((target: EditorTarget) => releaseLeaseOnExit(auth, target), [auth]);
  const hold = useFormHold({ api, session, editing: entered && mayWrite, may: mayWrite, otherwise: !mayWrite, release, fieldAt: (at) => (at.id === id ? ALT : null) });
  const { claims, takeOver: takeField, lease } = hold;
  const claimed = claims.has(ALT);
  const locked = hold.readOnly || claimed;
  const enter = () => {
    if (entered) return;
    setEntered(true);
    form.entered = true;
    void session.reread();
  };

  const uses = useQuery({
    queryKey: ["where-used", picture.id, ctx.changeset, "count"],
    enabled: mayRun(access, "entries.whereUsed"),
    staleTime: 60_000,
    queryFn: async () => {
      const page = await api.call("entries.whereUsed", { entry: picture.id, limit: 50, ...(ctx.changeset ? { changeset: ctx.changeset } : {}) });
      return { count: new Set(page.items.map((i) => i.from.id)).size, more: page.next !== null };
    },
  });
  // What the form's own boxes read, from the picture.
  const inside = useMemo(
    () => ({ ...ctx, session, readOnly: locked, entryType: picture.type, claims, takeOverField: (at: string) => { setEntered(true); form.entered = true; void takeField(at); }, conflictAt: (at: string) => session.conflictAt(at), heldAt: (at: string) => session.heldAt(at), valueAt: (at: string) => session.valueAt(at) }),
    [ctx, session, locked, claims, takeField, picture.type, form],
  );

  const value = session.valueAt(ALT);
  const text = typeof value === "string" ? value : "";
  const held = session.heldAt(ALT).filter((h) => !claimed || h.refusal.reason !== LEASED);
  const problems = session.placedWarnings.filter((p) => p.path === ALT).map((p) => p.warning);
  const decorative = session.valueAt(DECORATIVE) === true;
  const decorativeHeld = session.heldAt(DECORATIVE);
  const decorativeProblems = session.placedWarnings.filter((p) => p.path === DECORATIVE).map((p) => p.warning);
  const mine = ownTextFor(ctx.model, owner, field);
  const { count, more } = uses.data ?? { count: 0, more: false };
  const says = [
    mine ? t("picture.text.own", { field: fieldLabel(ctx.model, owner, mine) }) : null,
    more ? t("picture.text.many", { count }) : count > 1 ? t("picture.text.places", { count }) : t("picture.text.everywhere"),
  ].filter((s): s is string => s !== null).join(" ");
  const state = session.state === "unsaved" ? t("editor.save.unsaved") : session.state === "saving" ? t("editor.save.saving") : session.state === "saved" && savedAt !== null ? t("editor.save.saved") : null;
  return (
    <div className="picture-text" data-testid="picture-text">
      <label className="field-sublabel" htmlFor={id}>
        {t("picture.text")}
      </label>
      {mayWrite ? (
        <LeaseNotice
          lease={lease}
          form={form}
          testId="picture-lease"
          onTakeOver={() => {
            setEntered(true);
            form.entered = true;
            void hold.takeOverAll().then(() => session.reread());
          }}
        />
      ) : null}
      {claimed && !hold.readOnly ? (
        <FormContext.Provider value={inside}>
          <ClaimNote field={ALT} id={`${id}-claim`} />
        </FormContext.Provider>
      ) : null}
      <textarea
        id={id}
        className="input textarea"
        rows={2}
        value={text}
        readOnly={locked && session.goesOn === null}
        aria-invalid={held.length > 0 || problems.length > 0 ? true : undefined}
        aria-describedby={`${claimed && !hold.readOnly ? `${id}-claim ` : ""}${id}-says${problems.length > 0 ? ` ${id}-problems` : ""}${held.length > 0 ? ` ${id}-refused` : ""}`}
        {...(def.constraints.maxLength !== undefined ? { maxLength: def.constraints.maxLength } : {})}
        onFocus={enter}
        onChange={(e) => {
          const next = e.target.value;
          session.set(ALT, next === "" && def.nullable ? null : next, next === "" && !def.nullable);
        }}
        onBlur={() => void session.flush()}
      />
      {decorativeDef ? (
        <>
          <CheckboxField
            isSelected={decorative}
            isDisabled={locked && session.goesOn === null}
            describedBy={decorativeProblems.length > 0 ? `${id}-decorative-hint ${id}-decorative-problems` : `${id}-decorative-hint`}
            onChange={(checked) => {
              enter();
              session.set(DECORATIVE, checked);
              void session.flush();
            }}
          >
            {t("picture.decorative")}
          </CheckboxField>
          <p id={`${id}-decorative-hint`} className="field-description">
            {t("picture.decorative.hint")}
          </p>
        </>
      ) : null}
      <p id={`${id}-says`} className="field-description">
        {says}
      </p>
      <p className="muted picture-text-state" role="status">
        {state}
      </p>
      <FieldProblems id={problems.length > 0 ? `${id}-problems` : undefined} problems={problems} />
      <FieldProblems id={decorativeProblems.length > 0 ? `${id}-decorative-problems` : undefined} problems={decorativeProblems} />
      <FormContext.Provider value={inside}>
        {held.length > 0 ? <RefusedBox id={`${id}-refused`} path={ALT} held={held} /> : null}
        {decorativeHeld.length > 0 ? <RefusedBox id={`${id}-decorative-refused`} path={DECORATIVE} held={decorativeHeld} /> : null}
        {session.conflictAt(ALT) ? <ConflictBox path={ALT} field={def} /> : null}
        {decorativeDef && session.conflictAt(DECORATIVE) ? <ConflictBox path={DECORATIVE} field={decorativeDef} /> : null}
      </FormContext.Provider>
    </div>
  );
}
