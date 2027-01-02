// Create redirect: an ordinary entry of the model's redirect type (docs/spec/03-content-model.md), from an address people or
// bots asked for to a page, made where the person's edits go and opened in its editor, where it is published as anything
// is. The core checks it as it checks any other; its refusal shows as it comes.
import { useNavigate } from "@tanstack/react-router";
import { useEffect, useRef, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import type { MadeEntry, NewRedirectValues } from "@aronia-cms/admin-extensions";
import { ProblemNotice } from "../../components/Problem.js";
import { Button } from "../../components/ui.js";
import { EntryPicker } from "../../editor/Picker.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import { writtenPath } from "../../model/redirects.js";
import { useOtherLanguage } from "./ContentLayout.js";
import { useCreateRedirect } from "./createRedirect.js";
import { redirectTargets, redirectType } from "./rules.js";

export function RedirectDialog({
  isOpen,
  onClose,
  model,
  site,
  address,
  onMade,
  onBusyChange,
}: {
  isOpen: boolean;
  onClose: () => void;
  model: FormModel;
  site: string;
  address: NewRedirectValues;
  onMade?: ((made: MadeEntry) => void) | undefined;
  onBusyChange?: ((busy: boolean) => void) | undefined;
}) {
  const { t } = useI18n();
  const [busy, setBusy] = useState(false);
  return (
    <ModalOverlay
      className="modal-overlay"
      isOpen={isOpen}
      onOpenChange={(open) => (open || busy ? undefined : onClose())}
      isDismissable={!busy}
      isKeyboardDismissDisabled={busy}
    >
      <Modal className="modal">
        <Dialog className="dialog" data-testid="redirect-dialog">
          <Heading slot="title" className="dialog-title">
            {t("redirects.dialog.title")}
          </Heading>
          <RedirectForm
            onClose={onClose}
            model={model}
            site={site}
            address={address}
            onMade={onMade}
            onBusy={(next) => {
              setBusy(next);
              onBusyChange?.(next);
            }}
          />
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

function RedirectForm({
  onClose,
  model,
  site,
  address,
  onMade,
  onBusy,
}: {
  onClose: () => void;
  model: FormModel;
  site: string;
  address: NewRedirectValues;
  onMade?: ((made: MadeEntry) => void) | undefined;
  onBusy: (busy: boolean) => void;
}) {
  const { t } = useI18n();
  const language = useOtherLanguage(site)(address.locale ?? null);
  const navigate = useNavigate();
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  const pages = redirectTargets(model, site).map((ty) => ty.key);
  const [target, setTarget] = useState<{ id: string; type: string; title: string | null } | null>(address.suggestion && pages.includes(address.suggestion.type) ? address.suggestion : null);
  const [picking, setPicking] = useState(false);
  const { create: make, error, busy, changeset } = useCreateRedirect(redirectType(model), site);
  const create = async () => {
    if (!target) return;
    onBusy(true);
    let made: Awaited<ReturnType<typeof make>> = null;
    try {
      made = await make({ from: writtenPath(address.path), to: { id: target.id, type: target.type }, fromLocale: address.locale });
      if (!made) return;
      onMade?.({ id: made.entry.id, type: made.entry.type, locale: made.entry.locale, changeset: made.changeset });
      onClose();
    } finally {
      onBusy(false);
    }
    if (made !== null && mounted.current) void navigate({ to: "/entries/$id", params: { id: made.entry.id }, search: made.changeset ? { changeset: made.changeset } : {} });
  };
  return (
    <form
      className="create-step"
      onSubmit={(event) => {
        event.preventDefault();
        if (!busy) void create();
      }}
    >
      <dl className="redirect-facts">
        <dt>{t("redirects.dialog.from")}</dt>
        <dd>
          <code data-testid="redirect-from">{address.path}</code>
          {language ? <span className="muted"> {language}</span> : null}
        </dd>
        <dt>{t("redirects.dialog.to")}</dt>
        <dd>
          {target ? (
            <span data-testid="redirect-to">
              <strong>{target.title ?? t("entry.untitled")}</strong> <span className="muted">{typeLabel(model, target.type)}</span>
            </span>
          ) : null}
          <Button size="sm" onPress={() => setPicking(true)} data-testid="redirect-choose">
            {t(target ? "redirects.page.change" : "redirects.page.choose")}
          </Button>
        </dd>
      </dl>
      {address.suggestion?.note && target?.id === address.suggestion.id ? <p className="muted">{address.suggestion.note}</p> : null}
      <p className="muted">
        {t(changeset ? "picker.create.whereChangeset" : "picker.create.whereShared")} {t("redirects.dialog.then")}
      </p>
      {error ? <ProblemNotice error={error} /> : null}
      <div className="dialog-actions">
        <Button onPress={onClose} isDisabled={busy}>
          {t("common.cancel")}
        </Button>
        <Button type="submit" variant="primary" isDisabled={target === null} isPending={busy}>
          {t("redirects.dialog.create")}
        </Button>
      </div>
      <EntryPicker isOpen={picking} onOpenChange={setPicking} targets={pages} model={model} changeset={changeset} title={t("redirects.page.pickerTitle")} site={site} mayCreate={false} onPick={setTarget} />
    </form>
  );
}
