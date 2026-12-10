// The built-in field editors, one registry entry per kind (and format) of docs/spec/13-admin.md's table. Rich text's
// editor (TipTap) loads as its own chunk; a kind with no entry here shows as read-only JSON.
import { BooleanEditor, ColorEditor, DateEditor, DecimalEditor, EnumEditor, GeoEditor, InstantEditor, JsonEditor, ListEditor, NumberEditor, SlugEditor, TextEditor, TimeEditor } from "./fields.js";
import { ComponentEditor, ComponentsEditor, ObjectEditor, ObjectsEditor } from "./lists.js";
import { AssetEditor, BlobEditor, LinkEditor, RefEditor, RefsEditor } from "./references.js";
import { EditorRegistry } from "./registry.js";
import { RichTextField } from "./richtext/lazy.js";

export function builtInEditors(): EditorRegistry {
  return new EditorRegistry()
    .register({ kind: "text", component: TextEditor, patches: true, onPage: true })
    .register({ kind: "text", format: "color", component: ColorEditor })
    .register({ kind: "slug", component: SlugEditor })
    .register({ kind: "number", component: NumberEditor })
    .register({ kind: "decimal", component: DecimalEditor })
    .register({ kind: "boolean", component: BooleanEditor })
    .register({ kind: "date", component: DateEditor })
    .register({ kind: "time", component: TimeEditor })
    .register({ kind: "instant", component: InstantEditor })
    .register({ kind: "enum", component: EnumEditor, labelling: "group" })
    .register({ kind: "list", component: ListEditor, labelling: "group" })
    .register({ kind: "geo", component: GeoEditor, labelling: "group" })
    .register({ kind: "json", component: JsonEditor })
    .register({ kind: "richText", component: RichTextField, labelling: "group" })
    .register({ kind: "link", component: LinkEditor, labelling: "group" })
    .register({ kind: "ref", component: RefEditor, labelling: "group" })
    .register({ kind: "refs", component: RefsEditor, labelling: "group" })
    .register({ kind: "asset", component: AssetEditor, labelling: "group" })
    .register({ kind: "blob", component: BlobEditor, labelling: "group" })
    .register({ kind: "component", component: ComponentEditor, labelling: "group" })
    .register({ kind: "components", component: ComponentsEditor, labelling: "group" })
    .register({ kind: "object", component: ObjectEditor, labelling: "group" })
    .register({ kind: "objects", component: ObjectsEditor, labelling: "group" });
}
