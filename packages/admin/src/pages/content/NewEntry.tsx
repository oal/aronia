// New entries from the Content section (docs/spec/13-admin.md#content): New child page under a page of the tree (the
// types the manifest's tree rules allow there, then the picker's create step with the parent fixed), and New in a type's
// list. The create step is M12-B's (CreateEntry.tsx): the title and slug, an idempotency key per attempt, the tab's
// layer. Once made, the entry opens in the editor.
import { useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useRef, useState } from "react";
import { Dialog, Heading, Label, Modal, ModalOverlay, Radio, RadioGroup, Text } from "react-aria-components";
import type { MadeEntry } from "@aronia-cms/admin-extensions";
import { Button, Notice } from "../../components/ui.js";
import { CreateStep, type CreateScope, type FixedParent, type SuggestedParent } from "../../editor/CreateEntry.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel, type TypeDef } from "../../model/form.js";

export function NewEntryDialog({
  isOpen,
  onClose,
  types,
  scope,
  parent,
  heading,
  title,
  suggested,
  onCreated,
  onMade,
  onBusyChange,
  from = "typeList",
}: {
  isOpen: boolean;
  onClose: () => void;
  /** The types offered (the first step chooses among them when there are several). */
  types: readonly TypeDef[];
  scope: CreateScope;
  /** New child page: the page it goes under. */
  parent?: FixedParent | undefined;
  heading: string;
  /** The page a new one is put under unless the person picks another (the one on the stage). */
  suggested?: SuggestedParent | undefined;
  /** Told once the entry is made, as it opens. */
  onCreated?: ((id: string) => void) | undefined;
  /** Told as entries.create answers, before the entry is read. */
  onMade?: ((made: MadeEntry) => void) | undefined;
  /** Told when creating starts and ends. */
  onBusyChange?: ((busy: boolean) => void) | undefined;
  /** The title to begin with (a search that found nothing). */
  title?: string | undefined;
  /** Where the dialog was opened from: a type list or the command palette. */
  from?: "typeList" | "palette" | undefined;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const navigate = useNavigate();
  const client = useQueryClient();
  const mounted = useRef(true);
  /** An entry was made and the content refresh hasn't run yet. */
  const made = useRef(false);
  const refreshed = useRef(false);
  /** Whether the dialog is open now, for a create that answers after it closed. */
  const open = useRef(isOpen);
  open.current = isOpen;
  const refresh = useCallback(() => {
    if (!made.current || refreshed.current) return;
    refreshed.current = true;
    void client.invalidateQueries({ queryKey: ["content"] });
  }, [client]);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      refresh();
    };
  }, [refresh]);
  const [busy, setBusy] = useState(false);
  const [chosen, setChosen] = useState<string | null>(types.length === 1 ? (types[0]?.key ?? null) : null);
  const [choice, setChoice] = useState<string>(types[0]?.key ?? "");
  const [missing, setMissing] = useState<{ id: string; locale: string | null; changeset: string | null; languages: readonly string[] } | null>(null);
  useEffect(() => {
    if (!isOpen) {
      refresh();
      return;
    }
    made.current = false;
    refreshed.current = false;
    setBusy(false);
    setChosen(types.length === 1 ? (types[0]?.key ?? null) : null);
    setChoice(types[0]?.key ?? "");
    setMissing(null);
    // Each opening starts again from the type.
  }, [isOpen, refresh]);
  const type = chosen ? scope.model.types.get(chosen) : undefined;
  const openCreated = (id: string, locale: string | null, changeset: string | null) => {
    onClose();
    refresh();
    onCreated?.(id);
    if (!mounted.current) return;
    void navigate({
      to: "/entries/$id",
      params: { id },
      search: { ...(type?.localized && locale ? { locale } : {}), ...(changeset ? { changeset } : {}) },
    });
  };
  return (
    <ModalOverlay
      className="modal-overlay"
      isOpen={isOpen}
      onOpenChange={(open) => (open || busy ? undefined : onClose())}
      isDismissable={!busy}
      isKeyboardDismissDisabled={busy}
    >
      <Modal className="modal modal-wide">
        <Dialog className="dialog" data-testid="new-entry-dialog">
          <Heading slot="title" className="dialog-title">
            {heading}
          </Heading>
          {types.length === 0 ? (
            <>
              <p className="muted">{t("content.new.noTypes")}</p>
              <div className="dialog-actions">
                <Button onPress={onClose}>{t("common.cancel")}</Button>
              </div>
            </>
          ) : missing !== null ? (
            <>
              <Notice tone="warning" role="alert" testId="create-missing-languages">
                <p>{t("picker.create.missingLanguages", { languages: i18n.list(missing.languages.map((l) => i18n.languageName(l, true))) })}</p>
              </Notice>
              <div className="dialog-actions">
                <Button variant="primary" onPress={() => openCreated(missing.id, missing.locale, missing.changeset)}>
                  {t("picker.create.openMade")}
                </Button>
              </div>
            </>
          ) : type ? (
            <CreateStep
              types={[type]}
              scope={scope}
              from={from}
              parent={parent}
              suggested={suggested}
              title={title}
              onMade={(entry) => {
                made.current = true;
                onMade?.(entry);
                // Closed or gone while the create was out: there is nothing left to show, so refresh now.
                if (!mounted.current || !open.current) refresh();
              }}
              onBusy={(next) => {
                setBusy(next);
                onBusyChange?.(next);
              }}
              onBack={() => (types.length > 1 ? setChosen(null) : onClose())}
              onCreated={(entry, _created, changeset, missingLanguages) => {
                if (missingLanguages.length > 0) {
                  onCreated?.(entry.id);
                  setMissing({ id: entry.id, locale: entry.locale, changeset, languages: missingLanguages });
                  return;
                }
                openCreated(entry.id, entry.locale, changeset);
              }}
            />
          ) : (
            <form
              className="create-step"
              data-testid="new-entry-types"
              onSubmit={(e) => {
                e.preventDefault();
                setChosen(choice);
              }}
            >
              <RadioGroup className="radio-group" value={choice} onChange={setChoice}>
                <Label className="field-label">{parent ? t("content.new.typeUnder", { parent: parent.label }) : t("picker.create.type")}</Label>
                {types.map((ty) => (
                  <Radio key={ty.key} value={ty.key} className="radio-card">
                    <span className="radio-dot" aria-hidden="true" />
                    <span className="radio-text">
                      <span className="radio-label">{typeLabel(scope.model, ty.key)}</span>
                      {ty.description ? (
                        <Text slot="description" className="radio-description">
                          {scope.model.labels[`${ty.key}:description`] ?? ty.description}
                        </Text>
                      ) : null}
                    </span>
                  </Radio>
                ))}
              </RadioGroup>
              <p className="muted">{t(scope.changeset ? "picker.create.whereChangeset" : "picker.create.whereShared")}</p>
              <div className="dialog-actions">
                <Button onPress={onClose}>{t("common.cancel")}</Button>
                <Button type="submit" variant="primary">
                  {t("content.new.next")}
                </Button>
              </div>
            </form>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
