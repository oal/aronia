// The fields a page needs before it has an address, filled in where the page would show (docs/spec/13-admin.md#preview). The
// core names them (`sys.addressNeeds`). They are the form's own rows on the form's own session, so conflicts, leases and
// refusals hold here as they do there, and nothing is written that the person didn't choose.
import { useEffect, useRef, type FocusEvent, type KeyboardEvent } from "react";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { FieldDef } from "../../model/form.js";
import { RowIds, useForm } from "../context.js";
import { fromLocalInput, toLocalInput } from "../fields.js";
import { whyReadOnly } from "../Form.js";

/** What one press fills a date in with, in the browser's time zone; null for a field that isn't a date. */
export function valueNow(field: Pick<FieldDef, "kind">, now: Date): string | null {
  const local = toLocalInput(now.toISOString());
  return field.kind === "date" ? local.slice(0, 10) : field.kind === "instant" ? fromLocalInput(local) : null;
}

export interface AddressNeedsProps {
  type: string;
  fields: readonly FieldDef[];
  /** Everything is filled in and saved: the page waits only for the person to finish typing. */
  ready: boolean;
  /** The person is in here, and whether in a field: the page waits while they type. */
  onAt: (at: "field" | "button" | null) => void;
  /** These went, for the page, with the keyboard in them. */
  onGone: () => void;
}

export function AddressNeeds({ type, fields, ready, onAt, onGone }: AddressNeedsProps) {
  const { t } = useI18n();
  const form = useForm();
  const isIn = useRef(false);
  const latest = useRef({ onAt, onGone });
  latest.current = { onAt, onGone };
  useEffect(
    () => () => {
      latest.current.onAt(null);
      if (isIn.current) latest.current.onGone();
    },
    [],
  );
  const onFocus = (event: FocusEvent) => {
    isIn.current = true;
    onAt(event.target.closest(".form-field") !== null ? "field" : "button");
  };
  const onBlur = (event: FocusEvent) => {
    if (event.relatedTarget instanceof Node && event.currentTarget.contains(event.relatedTarget)) return;
    isIn.current = false;
    onAt(null);
  };
  const onKeyDown = (event: KeyboardEvent) => {
    // Done typing.
    if (event.key === "Enter" && !event.defaultPrevented && !event.nativeEvent.isComposing && event.target instanceof HTMLInputElement && event.target.closest(".form-field") !== null) event.target.blur();
  };
  return (
    <RowIds.Provider value="need">
      <div className="preview-needs" data-testid="preview-needs" onFocus={onFocus} onBlur={onBlur} onKeyDown={onKeyDown}>
        {fields.map((field) => {
          const now = form.readOnly || whyReadOnly(field, true, form.readOnlyFields, t) !== null ? null : valueNow(field, new Date());
          return (
            <div key={field.key} className="preview-need">
              {form.renderField(field, { type }, field.key)}
              {now === null ? null : (
                <Button
                  onPress={() => {
                    form.set(field.key, valueNow(field, new Date()));
                    form.flush();
                  }}
                  data-testid={`preview-need-now-${field.key}`}
                >
                  {t(field.kind === "date" ? "preview.noAddress.today" : "preview.noAddress.now")}
                </Button>
              )}
            </div>
          );
        })}
        {ready ? (
          <Button variant="primary" data-testid="preview-need-show">
            {t("preview.noAddress.show")}
          </Button>
        ) : null}
      </div>
    </RowIds.Provider>
  );
}
