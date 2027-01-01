import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../app.js";
import { describeProblem, type ProblemView } from "../api.js";
import { BarAction, DocumentPage, EmptyDocument, Read } from "../components/DocumentPage.js";
import { Icon } from "../components/icons.js";
import { ProblemNotice } from "../components/Problem.js";
import { Badge, Button, ConfirmDialog, Notice, TextInputField } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { keepIntent, takeKept } from "../model/intents.js";
import { signInUrl } from "../session.js";
import { useAutoNavigate } from "../navigation.js";
import { stepUpLink, stepUpWithResume, useResume } from "../stepUp.js";
import { ceremonyMessage, createPasskey, passkeysSupported } from "../webauthn.js";

type PasskeyList = AuthoringResult<"passkeys.list">;
type Passkey = PasskeyList["items"][number];

/** Whether removing one passkey would leave no way to sign in (no other passkey, password or identity provider). */
export function isLastSignInMethod(list: PasskeyList): boolean {
  return list.signIn.passkeys <= 1 && !list.signIn.password && list.signIn.providers.length === 0;
}

/** What the person was doing when the core asked them to confirm it's them: adding a passkey (with the name typed), or removing one. */
type PasskeyIntent = { act: "add"; name: string } | { act: "remove"; passkey: string };

/** Back from confirming it's them: what they were doing is theirs to finish. */
function Resumed() {
  const { t } = useI18n();
  return (
    <Notice tone="info" title={t("people.resumedTitle")} testId="passkeys-resumed" role="status">
      <p>{t("people.resumedText")}</p>
    </Notice>
  );
}

/** Your passkeys: list, add (a WebAuthn ceremony in this browser), remove (never your last way in without saying so). */
export function Passkeys({ resume = null }: { resume?: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, session, navigate: go } = useApp();
  const navigate = useAutoNavigate();
  const client = useQueryClient();
  const list = useQuery({ queryKey: ["passkeys"], queryFn: () => api.call("passkeys.list") });
  const [name, setName] = useState("");
  const [adding, setAdding] = useState(false);
  // In the dialog while a passkey is added, else on the page.
  const [problem, setProblem] = useState<ProblemView | null>(null);
  const [status, setStatus] = useState<string | null>(null);
  const [confirmingLast, setConfirmingLast] = useState<string | null>(null);
  const [confirming, setConfirming] = useState<Passkey | null>(null);

  const [resumed, setResumed] = useState(false);

  const failed = (error: unknown, doing: PasskeyIntent) => {
    const view = describeProblem(error, i18n);
    // The step-up page can confirm it's you only with a passkey or an identity provider; with neither, it can't, so the
    // problem (how to get a first passkey: a recovery link) is shown instead.
    const canStepUp = list.data === undefined || list.data.signIn.passkeys > 0 || list.data.signIn.providers.length > 0;
    const stepUp = stepUpLink(error);
    if (stepUp !== null && canStepUp) {
      go(stepUpWithResume(stepUp, keepIntent("passkeys", session.info?.user.id ?? null, doing).nonce, window.location.origin));
      return;
    }
    setStatus(null);
    setProblem(isAroniaError(error) ? view : { ...view, message: ceremonyMessage(error, i18n) });
  };

  const add = useMutation({
    mutationFn: async () => {
      const begun = await api.call("passkeys.beginRegistration");
      setStatus(t("passkeys.waiting"));
      const credential = await createPasskey(begun.options);
      return api.call("passkeys.register", { credential, ...(name.trim() ? { name: name.trim() } : {}) });
    },
    onSuccess: async (added) => {
      setAdding(false);
      setProblem(null);
      setName("");
      setStatus(added.name ? t("passkeys.added", { name: added.name }) : t("passkeys.addedUnnamed"));
      await client.invalidateQueries({ queryKey: ["passkeys"] });
    },
    onError: (error) => failed(error, { act: "add", name }),
  });

  const remove = useMutation({
    mutationFn: ({ id, last }: { id: string; last: boolean }) => api.call("passkeys.delete", { passkey: id, ...(last ? { allowLastSignInMethod: true } : {}) }),
    onSuccess: async (left) => {
      // The session began with that passkey and ended with it, as signing out would: back here after signing in another way.
      if (left.signedOut === true) {
        go(signInUrl("/admin/settings/passkeys"));
        return;
      }
      setProblem(null);
      setConfirmingLast(null);
      setStatus(t("passkeys.removed"));
      await client.invalidateQueries({ queryKey: ["passkeys"] });
    },
    onError: (error, { id }) => failed(error, { act: "remove", passkey: id }),
  });

  // Back from the step-up page: open what this tab was doing again. A press finishes it, as in People.
  useResume(resume, list.data !== undefined, (nonce, user) => {
    void navigate({ to: "/settings/passkeys", search: {}, replace: true });
    const kept = takeKept("passkeys", user, nonce);
    if (kept?.["act"] === "add") {
      setName(typeof kept["name"] === "string" ? kept["name"] : "");
      setAdding(true);
      setResumed(true);
    }
    if (kept === null) return false;
    const passkey = kept["act"] === "remove" ? list.data?.items.find((p) => p.id === kept["passkey"]) : undefined;
    if (passkey === undefined || !list.data) return true;
    setResumed(true);
    if (isLastSignInMethod(list.data)) setConfirmingLast(passkey.id);
    else setConfirming(passkey);
    return true;
  });

  const supported = passkeysSupported();
  const closeAdding = () => {
    setResumed(false);
    setAdding(false);
    setProblem(null);
    setStatus(null);
  };
  return (
    <DocumentPage
      title={t("settings.tab.passkeys")}
      trail={[{ label: t("nav.settings"), to: "/settings" }]}
      lede={t("passkeys.intro")}
      action={
        supported ? (
          <BarAction
            icon="plus"
            label={t("passkeys.add.button")}
            short={t("passkeys.add.short")}
            onPress={() => {
              setProblem(null);
              setStatus(null);
              setResumed(false);
              setAdding(true);
            }}
            testId="passkey-add"
          />
        ) : null
      }
      said={adding ? null : status}
    >
      {problem && !adding ? <ProblemNotice problem={problem} /> : null}
      {supported ? null : (
        <Notice tone="warning">
          <p>{t("passkeys.unsupported")}</p>
        </Notice>
      )}
      <Read query={list}>
        {(data) =>
          data.items.length === 0 ? (
            <EmptyDocument icon="key" title={t("passkeys.none")} />
          ) : (
            <ul className="cards">
              {data.items.map((p) => {
                const label = p.name ?? t("passkeys.unnamed");
                return (
                  <li key={p.id} className="card passkey">
                    <div className="passkey-row">
                      <span className="passkey-icon" aria-hidden="true">
                        <Icon name="key" />
                      </span>
                      <div className="passkey-main">
                        <p className="passkey-name">
                          <strong>{label}</strong> {p.backedUp ? <Badge tone="accent">{t("passkeys.synced")}</Badge> : null}
                        </p>
                        <p className="passkey-meta">{t("passkeys.meta", { added: i18n.dateTime(p.createdAt), used: p.lastUsedAt ? i18n.relative(p.lastUsedAt) : t("passkeys.neverUsed") })}</p>
                      </div>
                      {confirmingLast === p.id ? null : (
                        <Button
                          variant="danger"
                          size="sm"
                          isDisabled={remove.isPending}
                          onPress={() => {
                            setResumed(false);
                            if (isLastSignInMethod(data)) setConfirmingLast(p.id);
                            else setConfirming(p);
                          }}
                        >
                          {t("passkeys.remove")}
                          <span className="visually-hidden"> {label}</span>
                        </Button>
                      )}
                    </div>
                    {confirmingLast === p.id && resumed ? <Resumed /> : null}
                    {confirmingLast === p.id ? (
                      <Notice tone="warning" role="alert" title={t("passkeys.last.title")}>
                        <p>{t("passkeys.last.text")}</p>
                        <p>{t(p.current === true ? "passkeys.confirm.here" : "passkeys.confirm.elsewhere")}</p>
                        <div className="buttons">
                          <Button variant="danger" onPress={() => remove.mutate({ id: p.id, last: true })} isDisabled={remove.isPending}>
                            {t("passkeys.last.remove")}
                          </Button>
                          <Button autoFocus={resumed} onPress={() => setConfirmingLast(null)}>{t("passkeys.last.keep")}</Button>
                        </div>
                      </Notice>
                    ) : null}
                  </li>
                );
              })}
            </ul>
          )
        }
      </Read>
      <ModalOverlay className="modal-overlay" isOpen={adding} onOpenChange={(open) => (open ? undefined : closeAdding())} isDismissable={!add.isPending}>
        <Modal className="modal">
          <Dialog className="dialog" data-testid="passkey-dialog">
            <form
              onSubmit={(e) => {
                e.preventDefault();
                setProblem(null);
                add.mutate();
              }}
            >
              <Heading slot="title" className="dialog-title">
                {t("passkeys.add.title")}
              </Heading>
              <div className="dialog-body">
                {resumed ? <Resumed /> : null}
                <p>{t("passkeys.add.text")}</p>
                <TextInputField label={t("passkeys.add.name")} value={name} onChange={setName} maxLength={100} placeholder={t("passkeys.add.placeholder")} />
                <p role="status" className="muted">
                  {status ?? ""}
                </p>
                {problem ? <ProblemNotice problem={problem} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={closeAdding} isDisabled={add.isPending}>
                  {t("common.cancel")}
                </Button>
                <Button type="submit" variant="primary" isDisabled={add.isPending} data-testid="passkey-add-confirm">
                  {add.isPending ? t("passkeys.adding") : t("passkeys.add.button")}
                </Button>
              </div>
            </form>
          </Dialog>
        </Modal>
      </ModalOverlay>
      <ConfirmDialog
        isOpen={confirming !== null}
        onOpenChange={(open) => (open ? null : setConfirming(null))}
        title={t("passkeys.confirm.title", { name: confirming?.name ?? t("passkeys.unnamed") })}
        confirmLabel={t("passkeys.remove")}
        onConfirm={() => {
          if (confirming) remove.mutate({ id: confirming.id, last: false });
        }}
      >
        {resumed ? <Resumed /> : null}
        <p>{t("passkeys.confirm.text")}</p>
        <p>{t(confirming?.current === true ? "passkeys.confirm.here" : "passkeys.confirm.elsewhere")}</p>
      </ConfirmDialog>
    </DocumentPage>
  );
}
