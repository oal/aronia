// Create redirect: an ordinary entry of the model's redirect type (docs/spec/03-content-model.md), from an address people or
// bots asked for to a page, made where the person's edits go and opened in its editor, where it is published as anything
// is. The core checks it as it checks any other; its refusal shows as it comes.
import { useNavigate } from "@tanstack/react-router";
import { useRef, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import type { JsonValue } from "@aronia-cms/client";
import { useApp, useWorkingIn } from "../../app.js";
import { ProblemNotice } from "../../components/Problem.js";
import { Button } from "../../components/ui.js";
import { EntryPicker } from "../../editor/Picker.js";
import { useI18n } from "../../i18n/i18n.js";
import { allowedIn, typeLabel, type FormModel, type TypeDef } from "../../model/form.js";
import type { MissingAddress } from "./actions.js";
import { useOtherLanguage } from "./Finding.js";

/** The model's redirect type, when it has one. */
export function redirectType(model: FormModel): TypeDef | null {
  return [...model.types.values()].find((type) => type.redirects === true) ?? null;
}

/**
 * A counted address as a redirect's `from`, which is read as written in a URL: the path is counted decoded, so a `?` or `#` in it
 * is a character, and a `%` too, but in one that couldn't be decoded, which is counted as it was asked for. A `*` is one too (a
 * redirect from `/a/*` would be from everything below), and white space at the end is encoded, or the field would lose it.
 */
export function writtenPath(path: string): string {
  let decoded = true;
  try {
    decodeURIComponent(path);
  } catch {
    decoded = false;
  }
  return (decoded ? path.replaceAll("%", "%25") : path).replaceAll("?", "%3F").replaceAll("#", "%23").replaceAll("*", "%2A").replace(/\s+$/u, encodeURIComponent);
}

export function RedirectDialog({ isOpen, onClose, model, site, address }: { isOpen: boolean; onClose: () => void; model: FormModel; site: string; address: MissingAddress }) {
  const { t } = useI18n();
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(open) => (open ? undefined : onClose())} isDismissable>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="redirect-dialog">
          <Heading slot="title" className="dialog-title">
            {t("stats.redirect.title")}
          </Heading>
          <RedirectForm onClose={onClose} model={model} site={site} address={address} />
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

function RedirectForm({ onClose, model, site, address }: { onClose: () => void; model: FormModel; site: string; address: MissingAddress }) {
  const { t } = useI18n();
  const language = useOtherLanguage(site)(address.locale);
  const { api } = useApp();
  const { changeset } = useWorkingIn();
  const navigate = useNavigate();
  const [target, setTarget] = useState<{ id: string; type: string; title: string | null } | null>(address.suggestion ?? null);
  const [picking, setPicking] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  // The same attempt sent again (an answer lost on the way) makes no second redirect.
  const attempt = useRef<{ key: string; input: string } | null>(null);
  const type = redirectType(model);
  const pages = [...model.types.values()].filter((ty) => (ty.kind === "page" || ty.hasRoute) && allowedIn(ty, site)).map((ty) => ty.key);
  const create = async () => {
    if (!target || !type) return;
    setBusy(true);
    setError(null);
    const fields: Record<string, JsonValue> = {
      from: writtenPath(address.path),
      to: { kind: "internal", ref: { id: target.id, type: target.type }, anchor: null, query: null },
      ...(address.locale ? { fromLocale: address.locale } : {}),
    };
    const input = { type: type.key, site, ...(changeset ? { changeset } : { target: "shared" }), fields };
    const signature = JSON.stringify(input);
    if (attempt.current?.input !== signature) attempt.current = { key: crypto.randomUUID(), input: signature };
    try {
      const made = await api.call("entries.create", input, { idempotencyKey: attempt.current.key });
      onClose();
      await navigate({ to: "/entries/$id", params: { id: made.entry.id }, search: changeset ? { changeset } : {} });
    } catch (err) {
      setError(err);
      setBusy(false);
    }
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
        <dt>{t("stats.redirect.from")}</dt>
        <dd>
          <code data-testid="redirect-from">{address.path}</code>
          {language ? <span className="muted"> {language}</span> : null}
        </dd>
        <dt>{t("stats.redirect.to")}</dt>
        <dd>
          {target ? (
            <span data-testid="redirect-to">
              <strong>{target.title ?? t("entry.untitled")}</strong> <span className="muted">{typeLabel(model, target.type)}</span>
            </span>
          ) : null}
          <Button size="sm" onPress={() => setPicking(true)} data-testid="redirect-choose">
            {t(target ? "stats.redirect.change" : "stats.redirect.choose")}
          </Button>
        </dd>
      </dl>
      {address.suggestion && target?.id === address.suggestion.id ? <p className="muted">{t("stats.redirect.suggested")}</p> : null}
      <p className="muted">
        {t(changeset ? "picker.create.whereChangeset" : "picker.create.whereShared")} {t("stats.redirect.then")}
      </p>
      {error ? <ProblemNotice error={error} /> : null}
      <div className="dialog-actions">
        <Button onPress={onClose}>{t("common.cancel")}</Button>
        <Button type="submit" variant="primary" isDisabled={target === null} isPending={busy}>
          {t("stats.redirect.create")}
        </Button>
      </div>
      <EntryPicker isOpen={picking} onOpenChange={setPicking} targets={pages} model={model} changeset={changeset} title={t("stats.redirect.pickerTitle")} site={site} mayCreate={false} onPick={setTarget} />
    </form>
  );
}
