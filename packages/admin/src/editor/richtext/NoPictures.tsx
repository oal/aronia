// A picture pasted or dropped into a rich text (docs/spec/13-admin.md#rich-text), which holds no pictures of its own: what the
// person sees instead of nothing. It names the entry's picture field, and the components of this text that have a picture.
import { useMemo } from "react";
import { builtInLabel } from "../../components/fieldLabels.js";
import { Icon } from "../../components/icons.js";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { fieldLabel, typeLabel, type FieldDef, type FormModel } from "../../model/form.js";
import { useForm } from "../context.js";
import { revealPath } from "../reveal.js";

/** Whether something pasted or dropped has a picture in it: `only` a picture, or among `text`; null for none. Text a component was copied with isn't one. */
export function pictureIn(data: DataTransfer | null): "only" | "text" | null {
  if (!data) return null;
  const html = data.getData("text/html");
  if (html.includes("data-pm-slice")) return null;
  const file = [...data.files].some((f) => f.type.startsWith("image/"));
  const read = html === "" ? null : new DOMParser().parseFromString(html, "text/html").body;
  const pictures = read?.querySelector("img, picture") != null;
  const drawings = [...(read?.querySelectorAll("svg") ?? [])];
  read?.querySelectorAll("script, style").forEach((el) => el.remove());
  const words = read === null ? data.getData("text/plain").trim() !== "" : (read.textContent ?? "").trim() !== "";
  // Office programs add a picture of the text itself to the text.
  if (words) return pictures || drawings.some((svg) => !isIcon(svg)) ? "text" : null;
  return file || pictures || drawings.length > 0 ? "only" : null;
}

/** The largest side of a drawing that is an icon beside words, in pixels. */
const ICON = 48;

/** Whether a drawing is as small as an icon, or doesn't say how large it is. */
function isIcon(svg: SVGElement): boolean {
  const said = [svg.getAttribute("width"), svg.getAttribute("height")].map((v) => Number.parseFloat(v ?? ""));
  const sides = said.some(Number.isFinite) ? said : (svg.getAttribute("viewBox") ?? "").split(/[\s,]+/).slice(2).map(Number.parseFloat);
  return !sides.some((side) => side > ICON);
}

/** Whether a field takes a picture. */
function takesPicture(field: FieldDef, model: FormModel): boolean {
  if (field.kind !== "asset" || field.targets.length === 0 || field.hidden || field.retired || field.computed) return false;
  const types = field.targets.length > 0 ? field.targets : [...model.types.keys()];
  return types.some((key) => model.types.get(key)?.assetKind === "image");
}

/** The entry's first picture field that the person may fill in, which is where a picture for this text goes; null for none. */
export function usePictureField(): { key: string; label: string } | null {
  const { t } = useI18n();
  const { model, entryType, readOnlyFields } = useForm();
  return useMemo(() => {
    const field = model.types.get(entryType)?.fields.find((f) => takesPicture(f, model) && !f.readOnly && !readOnlyFields.has(f.key));
    return field ? { key: field.key, label: fieldLabel(model, { type: entryType }, field, builtInLabel(t)) } : null;
  }, [model, entryType, readOnlyFields, t]);
}

export function NoPictures({ components, onInsert, onClose }: { components: readonly string[]; onInsert: (type: string) => void; onClose: () => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { model, goTo } = useForm();
  const field = usePictureField();
  const holders = useMemo(() => components.filter((key) => model.types.get(key)?.fields.some((f) => takesPicture(f, model))), [components, model]);
  const label = field?.label ?? null;
  return (
    <div className="rt-no-pictures" role="alert" data-testid="rt-no-pictures">
      <Icon name="image" />
      <p>
        {t("rt.noPictures")} {label !== null ? t("rt.noPictures.field", { field: label }) : null}
      </p>
      <div className="buttons">
        {holders.map((key) => (
          <Button key={key} size="sm" icon="plus" onPress={() => { onClose(); onInsert(key); }} data-testid={`rt-picture-in-${key}`}>
            {t("rt.noPictures.insert", { type: typeLabel(model, key) })}
          </Button>
        ))}
        {field !== null ? (
          <Button size="sm" onPress={() => { onClose(); (goTo ?? revealPath)(field.key); }} data-testid="rt-picture-field">
            {t("rt.noPictures.go", { field: label! })}
          </Button>
        ) : null}
        <Button size="sm" variant="quiet" onPress={onClose}>
          {t("common.close")}
        </Button>
      </div>
    </div>
  );
}
