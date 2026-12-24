// A placeholder hint on an empty field in preview (docs/spec/07-frontend.md#field-hints): its label and placeholder
// from the read's `sys.hints`, addressed like `editable()` so the overlay focuses the field and can edit plain text from
// empty. Nothing outside preview, or when the read has no hint for the field: published HTML is unchanged.
import type { ReactNode } from "react";
import { editableRef, hintFor, type EditableEntry, type Edit, type FieldHintProps } from "@aronia-cms/preview";
import { usePreview } from "./preview.js";

export type { FieldHintProps };

/** `FieldHint of={entry} field="heading"` in an entry, or `of={edit} field="headline"` in a component view. */
export function FieldHint<O extends EditableEntry | Edit>({ of, field }: FieldHintProps<O>): ReactNode {
  if (usePreview() === null) return null;
  const found = hintFor(of, String(field));
  if (found === null) return null;
  const { scope, hint } = found;
  return (
    <span
      className="aronia-hint"
      data-aronia={editableRef(scope.entry, scope.locale, scope.prefix + String(field))}
      data-aronia-hint=""
      data-kind={hint.kind}
      role="note"
      aria-label={`${hint.label}: ${hint.placeholder}`}
    >
      {hint.placeholder}
    </span>
  );
}
