// The fields that wait for the person to decide between two texts (docs/spec/13-admin.md#saving): what someone else saved
// over what they typed (a conflict), and what a publish changed under their draft (a marker). In the form's order. Holds no rule.
import type { TypeDef } from "../model/form.js";
import { topOf } from "../model/patch.js";
import type { EditorSession } from "./session.js";

export function decisionsOf(session: Pick<EditorSession, "conflictList" | "markers">, type: TypeDef): string[] {
  const at = (path: string) => {
    const index = type.fields.findIndex((f) => f.key === topOf(path));
    return index < 0 ? type.fields.length : index;
  };
  return [...new Set([...session.conflictList().map((c) => c.path), ...session.markers.map((m) => m.field)])].sort((a, b) => at(a) - at(b));
}
