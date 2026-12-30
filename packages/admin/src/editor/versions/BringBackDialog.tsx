// Which parts of an earlier version to bring back (docs/spec/13-admin.md#saving): the open language's text, and the shared fields,
// which change the entry's other languages too. Both are chosen to begin with, and go in one write. Holds no rule: what each
// changes, and whether it may, are the restore's dry run.
import { useEffect, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { ProblemNotice } from "../../components/Problem.js";
import { Button, CheckboxField } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { topField } from "../../model/diff.js";
import { partName, type DifferingPart, type Earlier } from "./useEarlier.js";

export function BringBackDialog({
  isOpen,
  onOpenChange,
  earlier,
  parts,
  when,
  fieldName,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  earlier: Pick<Earlier, "bringBack" | "others">;
  parts: readonly DifferingPart[];
  when: string;
  fieldName: (field: string) => string;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const [left, setLeft] = useState<readonly string[]>([]);
  useEffect(() => {
    if (isOpen) setLeft([]);
  }, [isOpen]);
  const differing = parts.filter((p) => p.changes.length > 0);
  const chosen = differing.filter((p) => p.refused === null && !left.includes(p.part.id));
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="bring-back-dialog">
          {({ close }) => (
            <>
              <Heading slot="title" className="dialog-title">
                {t("version.choose.title", { when })}
              </Heading>
              <div className="dialog-body bring-back">
                <p>{t("version.choose.text")}</p>
                {differing.map((p) => {
                  const about = `bring-back-${p.part.id}`;
                  return (
                    <div key={p.part.id} className="bring-back-part" data-testid="bring-back-part" data-part={p.part.locale ?? "invariant"}>
                      <CheckboxField isSelected={chosen.includes(p)} isDisabled={p.refused !== null} onChange={(on) => setLeft((was) => (on ? was.filter((id) => id !== p.part.id) : [...was, p.part.id]))} describedBy={about}>
                        {partName(p.part, i18n)}
                      </CheckboxField>
                      <div id={about} className="bring-back-about">
                        <p>{i18n.list([...new Set(p.changes.map((c) => topField(c.path)))].map(fieldName))}</p>
                        {p.part.locale === null && earlier.others.length > 0 ? <p className="bring-back-others">{t("version.choose.others", { languages: i18n.list(earlier.others.map((l) => i18n.languageName(l, true))) })}</p> : null}
                      </div>
                      {p.refused !== null ? <ProblemNotice error={p.refused} /> : null}
                    </div>
                  );
                })}
              </div>
              <div className="dialog-actions">
                <Button onPress={close}>{t("common.cancel")}</Button>
                <Button
                  variant="primary"
                  isDisabled={chosen.length === 0}
                  onPress={() => {
                    close();
                    earlier.bringBack(chosen);
                  }}
                  data-testid="bring-back-confirm"
                >
                  {t("version.bringBack")}
                </Button>
              </div>
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
