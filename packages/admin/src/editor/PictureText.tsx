// A picture's text for people who can't see it, beside the picture where it is used (docs/spec/13-admin.md#field-editors). It
// is the picture's own `alt`, so it goes everywhere the picture is used, which a line says. A model that gives this use a
// text of its own has it beside the field, and that one comes first. Written to the picture's entry in the form's layer.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useId, useRef, useState } from "react";
import { describeProblem } from "../api.js";
import { mayRun, useAccess, useApp } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, type FieldDef, type FieldOwner, type FormModel } from "../model/form.js";
import { rightsFor, writes } from "../model/rights.js";
import { useForm } from "./context.js";
import type { Entry } from "./session.js";
import { useUnfinished } from "./unfinished.js";

/** The field of a picture's type that its text is in, as the core gives it to pages (`alt`). */
const ALT = "alt";
/** How long a pause in the typing lasts before the text is saved. */
const SAVE_AFTER_MS = 1000;

/** The text field beside a picture's that is this use's own text for it: `alt`, `altText`, `heroAlt` or `heroAltText`. */
export function ownTextFor(model: FormModel, owner: FieldOwner, picture: FieldDef): FieldDef | null {
  const fields = ("type" in owner ? model.types.get(owner.type)?.fields : model.objects.get(owner.object)?.fields) ?? [];
  const key = picture.key.toLowerCase();
  const names = [`${key}alt`, `${key}alttext`, "alt", "alttext"];
  const found = fields.filter((f) => f.kind === "text" && !f.computed && !f.retired && names.includes(f.key.toLowerCase()));
  return found.sort((a, b) => names.indexOf(a.key.toLowerCase()) - names.indexOf(b.key.toLowerCase()))[0] ?? null;
}

export function PictureText({ picture, owner, field, readOnly }: { picture: Entry; owner: FieldOwner; field: FieldDef; readOnly: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  const { api } = useApp();
  const access = useAccess().data;
  const client = useQueryClient();
  const id = useId();
  const type = ctx.model.types.get(picture.type);
  const def = type?.fields.find((f) => f.key === ALT && f.kind === "text");
  const written = typeof picture.fields[ALT] === "string" ? picture.fields[ALT] : "";
  const [text, setText] = useState(written);
  const [state, setState] = useState<"idle" | "saving" | "saved">("idle");
  const [failure, setFailure] = useState<string | null>(null);
  const saved = useRef(written);
  const now = useRef(text);
  now.current = text;
  const locale = def?.localized ? ctx.locale : null;
  /** The picture has nothing in this language yet: the first text makes it. */
  const missing = useRef(false);
  missing.current ||= locale !== null && !(picture.sys.locales ?? []).includes(locale);
  // Written elsewhere since: taken where nothing is being typed.
  useEffect(() => {
    if (now.current === saved.current) setText(written);
    saved.current = written;
  }, [written]);
  useUnfinished(text !== written && text !== saved.current);

  const uses = useQuery({
    queryKey: ["where-used", picture.id, ctx.changeset, "count"],
    enabled: mayRun(access, "entries.whereUsed"),
    staleTime: 60_000,
    queryFn: async () => {
      const page = await api.call("entries.whereUsed", { entry: picture.id, limit: 50, ...(ctx.changeset ? { changeset: ctx.changeset } : {}) });
      return new Set(page.items.map((i) => i.from.id)).size;
    },
  });

  const writing = useRef<Promise<void> | null>(null);
  const save = useCallback(async () => {
    // One at a time: what is typed during a write goes with the next.
    while (writing.current) await writing.current;
    const value = now.current.trim() === "" ? "" : now.current;
    if (value === saved.current) return;
    const layer = ctx.changeset ? { changeset: ctx.changeset } : { target: "shared" };
    const write = async () => {
      setState("saving");
      setFailure(null);
      try {
        const answer =
          missing.current && locale !== null
            ? await api.call("entries.addLocale", { entry: picture.id, locale, fields: { [ALT]: value }, ...layer })
            : await api.call("entries.update", { entry: picture.id, ...(locale ? { locale } : {}), set: { [ALT]: value === "" ? null : value }, ...layer });
        missing.current = false;
        saved.current = value;
        ctx.titles.remember(picture.id, { title: answer.entry.sys.title ?? (value || null), type: picture.type, url: null });
        setState("saved");
        void client.invalidateQueries({ queryKey: ["asset-file", picture.id] });
      } catch (error) {
        setState("idle");
        setFailure(describeProblem(error, i18n).message);
      }
    };
    writing.current = write().finally(() => (writing.current = null));
    await writing.current;
  }, [api, client, ctx.changeset, ctx.titles, i18n, locale, picture.id, picture.type]);
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const latest = useRef(save);
  latest.current = save;
  // Taken away with a text on its way: it is written still.
  useEffect(
    () => () => {
      clearTimeout(timer.current);
      void latest.current();
    },
    [],
  );

  if (!type || !def) return null;
  const locked = readOnly || !mayRun(access, "entries.update") || !writes(rightsFor(access, picture.sys.site, picture.type, picture.sys.rights));
  const own = ownTextFor(ctx.model, owner, field);
  const count = uses.data ?? 0;
  const says = [own ? t("picture.text.own", { field: fieldLabel(ctx.model, owner, own) }) : null, count > 1 ? t("picture.text.places", { count }) : t("picture.text.everywhere")].filter((s): s is string => s !== null).join(" ");
  return (
    <div className="picture-text" data-testid="picture-text">
      <label className="field-sublabel" htmlFor={id}>
        {t("picture.text")}
      </label>
      <textarea
        id={id}
        className="input textarea"
        rows={2}
        value={text}
        readOnly={locked}
        aria-describedby={`${id}-says`}
        {...(def.constraints.maxLength !== undefined ? { maxLength: def.constraints.maxLength } : {})}
        onChange={(e) => {
          setText(e.target.value);
          setState("idle");
          clearTimeout(timer.current);
          timer.current = setTimeout(() => void latest.current(), SAVE_AFTER_MS);
        }}
        onBlur={() => {
          clearTimeout(timer.current);
          void latest.current();
        }}
      />
      <p id={`${id}-says`} className="field-description">
        {says}
      </p>
      <p className="muted picture-text-state" role="status">
        {state === "saving" ? t("editor.save.saving") : state === "saved" ? t("editor.save.saved") : null}
      </p>
      {failure ? (
        <p className="field-local-error" role="alert">
          {failure}
        </p>
      ) : null}
    </div>
  );
}
