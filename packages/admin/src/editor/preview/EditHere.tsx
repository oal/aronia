// "Edit this", beside text double-clicked while browsing (docs/spec/13-admin.md#modes): the page says which field the text is of
// (`aronia:offer`), and only a field the person may change gets the button. It goes when the page says so (a scroll, another
// press, Escape there), and at a press or Escape here. The word is selected too, so Comment stands beside it in the same control. The admin draws it, so the site can't press it. Holds no rule: what
// the person may change is what the core said.
import { useEffect, useLayoutEffect, useRef } from "react";
import { useQuery } from "@tanstack/react-query";
import { mayRun, useAccess, useApp } from "../../app.js";
import { useComments } from "../../comments/CommentsProvider.js";
import { stageBottom } from "../../components/frame.js";
import { Icon } from "../../components/icons.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import { isObject } from "../../model/diff.js";
import { shapeOf, type FieldView, type FormModel, type TypeDef } from "../../model/form.js";
import { getAt } from "../../model/patch.js";
import { readOnlyFieldsOf, rightsFor, writes } from "../../model/rights.js";
import { whyReadOnly } from "../Form.js";
import { fieldWords, placeField } from "../surface/fieldPlace.js";
import { inWindow } from "../surface/FieldPopover.js";
import type { EditOffer, PreviewChannel } from "./link.js";

/** Whether the form has the path's field and would let the person change it. */
export function writable(model: FormModel, type: TypeDef, view: FieldView, path: string, readOnlyFields: ReadonlySet<string>, t: I18n["t"]): boolean {
  const place = placeField(model, type, view, path, fieldWords(model, t));
  return place !== null && [...place.inside, ...(place.item ? [] : place.rows)].every((row) => whyReadOnly(row.field, row.depth === 0, readOnlyFields, t) === null);
}

const GAP = 6;
const EDGE = 8;

export function EditHere({
  offer,
  channel,
  changeset,
  model,
  own,
  onEdit,
  onClose,
}: {
  offer: EditOffer;
  channel: PreviewChannel;
  changeset: string | null;
  model: FormModel;
  /** Whether the open form lets the person change it; null for another entry's text, or another language's. */
  own: boolean | null;
  onEdit: () => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const { api } = useApp();
  const access = useAccess().data;
  const comments = useComments();
  const button = useRef<HTMLDivElement>(null);
  const other = useQuery({
    queryKey: ["editor-other-entry", offer.entry, offer.locale, changeset],
    enabled: own === null,
    retry: false,
    queryFn: () => api.call("entries.get", { entry: offer.entry, locale: offer.locale, changeset }),
  }).data;
  const type = other ? model.types.get(other.type) : undefined;
  const theirs =
    own === null && other !== undefined && type !== undefined && mayRun(access, "entries.update") && writes(rightsFor(access, other.sys.site, type.key, other.sys.rights))
      ? writable(model, type, { valueAt: (path) => getAt(isObject(other.fields) ? other.fields : {}, path, shapeOf(model, type.key)) }, offer.path, readOnlyFieldsOf(access, type, other.sys.site, other.sys.rights), t)
      : false;
  const shown = own ?? theirs;
  const selection = comments?.selection ?? null;
  const setJoined = comments?.setJoined;
  useEffect(() => {
    if (!shown) return;
    setJoined?.(true);
    return () => setJoined?.(false);
  }, [shown, setJoined]);
  // Over the word, or under it where there is no room, inside the stage.
  useLayoutEffect(() => {
    const el = button.current;
    if (el === null) return;
    const word = inWindow(channel.element, offer.word);
    const stage = channel.element?.closest(".editor-stage")?.getBoundingClientRect();
    const [left, right, top] = [stage?.left ?? 0, stage?.right ?? window.innerWidth, stage?.top ?? 0];
    const above = word.top - GAP - el.offsetHeight;
    el.style.setProperty("left", `${Math.round(Math.max(left + EDGE, Math.min(word.left, right - EDGE - el.offsetWidth)))}px`);
    el.style.setProperty("top", `${Math.round(above >= top + EDGE ? above : Math.min(word.bottom + GAP, stageBottom() - EDGE - el.offsetHeight))}px`);
  }, [offer, channel, shown, selection === null]);
  useEffect(() => {
    const onPress = (event: Event) => {
      if (!(event.target instanceof Node) || !button.current?.contains(event.target)) onClose();
    };
    const onKey = (event: KeyboardEvent) => {
      if (event.key === "Escape") onClose();
    };
    document.addEventListener("pointerdown", onPress, true);
    document.addEventListener("keydown", onKey, true);
    window.addEventListener("resize", onClose);
    return () => {
      document.removeEventListener("pointerdown", onPress, true);
      document.removeEventListener("keydown", onKey, true);
      window.removeEventListener("resize", onClose);
    };
  }, [onClose]);
  if (!shown) return null;
  return (
    <div ref={button} className="edit-here">
      <button type="button" onClick={onEdit} data-testid="edit-here">
        <Icon name="pencil" />
        <span>{own === null ? t("preview.other.edit", { title: other?.sys.title ?? t("entry.untitled") }) : t("preview.editThis")}</span>
      </button>
      {selection !== null && comments !== null ? (
        <button
          type="button"
          onClick={() => {
            onClose();
            comments.begin(selection);
          }}
          data-testid="edit-here-comment"
        >
          <Icon name="comment" />
          <span>{t("comments.write")}</span>
        </button>
      ) : null}
    </div>
  );
}
