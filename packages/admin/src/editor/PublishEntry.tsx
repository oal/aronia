// Publishing from the entry editor (docs/spec/13-admin.md#publishing). From the shared draft: the form writes what it
// holds, entries.publish runs as a dry run and the dialog shows what would go live (the locales, the fields that change,
// the addresses) or why not (its problems on their fields, an entry that must publish first), then publishes with the
// dry run's confirm token. The dry run always runs: when it answers approvalRequired, the dialog switches to Request
// review (access.mine only names the editor's button). Requesting review moves the shared draft into a new changeset
// (changesets.addEntry with move, after its dry run, whose leasedBy warnings are shown first) and sends it for review;
// each step carries an idempotency key, and a step that fails keeps what the earlier ones made, so trying again resumes
// there (the changeset made is linked meanwhile). Closed after the move but before the review went out, the dialog
// tells the editor (onMoved), which says where the work now is. In a changeset, the editor's publish is the changeset's
// (PublishChangesetDialog). Nothing here decides what may publish.
import { useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useRef, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { dryRunOutdated } from "../api.js";
import { mayRun, useApp, useWorkingIn, type Access } from "../app.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { refreshAfterChange } from "../components/refresh.js";
import { Button, Notice, TextAreaField, TextInputField } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, type FormModel, type TypeDef } from "../model/form.js";
import { writes, type Rights } from "../model/rights.js";
import { PublishProblems } from "../pages/changeset/PublishProblems.js";
import type { EditorSession, EditorTarget } from "./session.js";

type Result = AuthoringResult<"entries.publish">;

/**
 * Whether the actor publishes an entry of a type on a site without approval, as access.mine reports it (the site and
 * type's row; for an entry outside any site, its `unsited` row; else the actor's overall answer); true while it is
 * unknown. It only names the editor's button: the dialog's dry run decides.
 */
export function publishesDirectly(access: Access | undefined, site: string | null, type: string): boolean {
  if (access === undefined) return true;
  const rows = site ? access.sites.filter((s) => s.site === site).flatMap((s) => s.types) : (access.unsited ?? []);
  const own = rows.find((ty) => ty.type === type);
  return own ? own.publishDirectly : access.publishDirectly;
}

/** What publishing an entry is from where the person works: the changeset's, the entry's own, a review request, or not theirs (null). */
export type PublishAction = "changeset" | "entry" | "request" | null;

/** Which of them the core's answers (access.mine, and the entry's rights) leave to offer. It names a button only: the dialog's dry run decides. */
export function publishActionFor(access: Access | undefined, { changeset, site, type, rights }: { changeset: string | null; site: string | null; type: string; rights: Rights }): PublishAction {
  if (changeset !== null) return mayRun(access, "changesets.publish") ? "changeset" : null;
  if (publishesDirectly(access, site, type)) return mayRun(access, "entries.publish") && rights.variant.includes("content.publish") ? "entry" : null;
  return mayRun(access, "changesets.create") && mayRun(access, "changesets.addEntry") && mayRun(access, "entries.update") && writes(rights) ? "request" : null;
}

/** The top field a change's path is in (`sections[k:7Hq2].headline` is in `sections`). */
export function topField(path: string): string {
  const at = path.search(/[.[#]/);
  return at === -1 ? path : path.slice(0, at);
}

type Step =
  | { kind: "checking" }
  | { kind: "ready"; dry: Result; token: string | null }
  | { kind: "refused"; error: unknown }
  | { kind: "publishing"; dry: Result; token: string | null }
  | { kind: "request" }
  | { kind: "leased"; warnings: string[] };

/** What a review request has made so far: kept when a step fails, so trying again goes on from there. */
interface Requested {
  changeset: string | null;
  /** The new changeset's version, for abandoning it when the person stops at the lease warning. */
  version: number | null;
  moved: boolean;
}

/** A fresh idempotency key. */
function newKey(): string {
  return typeof crypto.randomUUID === "function" ? crypto.randomUUID() : `${Date.now()}-${Math.random().toString(16).slice(2)}`;
}

export function PublishEntryDialog({
  isOpen,
  onOpenChange,
  session,
  target,
  model,
  type,
  title,
  onPublished,
  onMoved,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  /** The open form, whose edits are written before publishing (a list, which has none, leaves it out). */
  session?: Pick<EditorSession, "flush">;
  target: Pick<EditorTarget, "entry">;
  model: FormModel;
  type: TypeDef;
  title: string;
  onPublished: (result: Result) => void;
  /** Closed after the shared draft moved into the changeset made for the request, without going there. */
  onMoved?: (changeset: { id: string; title: string }) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const navigate = useNavigate();
  const working = useWorkingIn();
  const [step, setStep] = useState<Step>({ kind: "checking" });
  const [error, setError] = useState<unknown>(null);
  const [name, setName] = useState("");
  const [comment, setComment] = useState("");
  const [busy, setBusy] = useState(false);
  const requested = useRef<Requested>({ changeset: null, version: null, moved: false });
  const keys = useRef({ create: newKey(), move: newKey(), review: newKey() });
  const [made, setMade] = useState<string | null>(null);
  const [rechecked, setRechecked] = useState(false);
  // Whether the dialog closed to go to the changeset (its page after the request, or the link in the notice).
  const leftForChangeset = useRef(false);

  /** Closing: when the shared draft moved and the person stays here, the editor is told where the work went. */
  const openChange = (open: boolean) => {
    const { changeset, moved } = requested.current;
    if (!open && moved && changeset !== null && !leftForChangeset.current) onMoved?.({ id: changeset, title: name.trim() });
    onOpenChange(open);
  };

  const check = (live: () => boolean) => {
    setStep({ kind: "checking" });
    void (async () => {
      try {
        await session?.flush();
        let token: string | null = null;
        const dry = await api.call("entries.publish", { entry: target.entry }, { dryRun: true, onConfirmToken: (tk) => (token = tk) });
        if (live()) setStep({ kind: "ready", dry, token });
      } catch (err) {
        if (!live()) return;
        // Publishing needs approval: the dialog goes on to Request review.
        if (isAroniaError(err) && err.reason === "approvalRequired") setStep({ kind: "request" });
        else setStep({ kind: "refused", error: err });
      }
    })();
  };

  useEffect(() => {
    if (!isOpen) return;
    let live = true;
    setError(null);
    setBusy(false);
    setName(t("publish.request.defaultTitle", { title }));
    setComment("");
    requested.current = { changeset: null, version: null, moved: false };
    keys.current = { create: newKey(), move: newKey(), review: newKey() };
    setMade(null);
    setRechecked(false);
    leftForChangeset.current = false;
    check(() => live);
    return () => {
      live = false;
    };
    // Checked again each time the dialog opens.
  }, [isOpen]);

  const publish = () => {
    if (step.kind !== "ready") return;
    const { dry, token } = step;
    setStep({ kind: "publishing", dry, token });
    setError(null);
    api
      .call("entries.publish", { entry: target.entry }, token ? { confirmToken: token } : {})
      .then(async (result) => {
        await refreshAfterChange(client, null);
        onOpenChange(false);
        onPublished(result);
      })
      .catch((err: unknown) => {
        // What the dry run showed changed meanwhile: show it again, checked anew.
        if (dryRunOutdated(err)) {
          setError(null);
          setRechecked(true);
          check(() => true);
          return;
        }
        setError(err);
        setStep({ kind: "ready", dry, token });
      });
  };

  // The shared draft moves into a new changeset, which goes to review; the tab then works in it, on its page. Each step
  // runs once: after a failure, trying again goes on from the step that failed.
  const requestReview = (moveAnyway: boolean) => {
    if (name.trim().length === 0) return;
    setBusy(true);
    setError(null);
    void (async () => {
      const done = requested.current;
      try {
        await session?.flush();
        if (done.changeset === null) {
          const created = await api.call("changesets.create", { title: name.trim() }, { idempotencyKey: keys.current.create });
          done.changeset = created.id;
          done.version = created.version;
          setMade(created.id);
        }
        const changeset = done.changeset;
        if (!done.moved) {
          let token: string | null = null;
          const dry = await api.call("changesets.addEntry", { changeset, entry: target.entry, move: true }, { dryRun: true, onConfirmToken: (tk) => (token = tk) });
          const leased = (dry.warnings ?? []).filter((w) => w.code === "leasedBy").map((w) => w.message);
          if (leased.length > 0 && !moveAnyway) {
            setStep({ kind: "leased", warnings: leased });
            setBusy(false);
            return;
          }
          await api.call("changesets.addEntry", { changeset, entry: target.entry, move: true }, { idempotencyKey: keys.current.move, ...(token ? { confirmToken: token } : {}) });
          done.moved = true;
        }
        await api.call("changesets.requestReview", { changeset, ...(comment.trim() ? { comment: comment.trim() } : {}) }, { idempotencyKey: keys.current.review });
        await refreshAfterChange(client, changeset);
        leftForChangeset.current = true;
        onOpenChange(false);
        await navigate({ to: "/changesets/$id", params: { id: changeset }, search: {} });
        working.follow(changeset);
      } catch (err) {
        // What was made stays (and is linked in the dialog); the next try goes on from the step that failed.
        if (done.changeset !== null) await refreshAfterChange(client, done.changeset);
        if (dryRunOutdated(err)) keys.current.move = newKey();
        setStep({ kind: "request" });
        setError(err);
        setBusy(false);
      }
    })();
  };

  // Stopping at the lease warning: the changeset made for the request is still empty, so it goes again.
  const cancelLeased = () => {
    const { changeset, version, moved } = requested.current;
    onOpenChange(false);
    if (changeset === null || version === null || moved) return;
    void (async () => {
      try {
        let token: string | null = null;
        await api.call("changesets.abandon", { changeset, version }, { dryRun: true, onConfirmToken: (tk) => (token = tk) });
        await api.call("changesets.abandon", { changeset, version }, token ? { confirmToken: token } : {});
      } catch {
        // It stays in the list of changesets, empty, where it can be abandoned.
      }
      await refreshAfterChange(client, changeset);
    })();
  };

  const madeNotice =
    made !== null && error !== null ? (
      <Notice tone="info" testId="publish-request-made">
        <p>
          {i18n.rich(requested.current.moved ? "publish.request.madeMoved" : "publish.request.made", {
            changeset: (
              <Link
                to="/changesets/$id"
                params={{ id: made }}
                search={{}}
                onClick={() => {
                  leftForChangeset.current = true;
                  onOpenChange(false);
                }}
              >
                {name.trim()}
              </Link>
            ),
          })}
        </p>
      </Notice>
    ) : null;

  const builtIn = builtInLabel(t);
  const shown = step.kind === "ready" || step.kind === "publishing" ? step.dry : null;
  const nothing = shown?.warnings.some((w) => w.code === "nothingToPublish") ?? false;
  const fields = shown ? [...new Set(shown.changes.map((c) => topField(c.path)))].map((key) => {
    const def = type.fields.find((f) => f.key === key);
    return def ? fieldLabel(model, { type: type.key }, def, builtIn) : key;
  }) : [];
  const parts = shown?.published?.parts ?? [];
  const locales = parts.flatMap((p) => (p.locale ? [i18n.languageName(p.locale)] : []));
  const invariant = parts.some((p) => p.locale === null) && type.localized;
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={openChange} isDismissable={step.kind !== "publishing" && !busy}>
      <Modal className="modal modal-wide">
        <Dialog className="dialog" data-testid="publish-entry">
          {({ close }) =>
            step.kind === "request" ? (
              <form
                onSubmit={(e) => {
                  e.preventDefault();
                  requestReview(false);
                }}
              >
                <Heading slot="title" className="dialog-title">
                  {t("publish.request.title", { title })}
                </Heading>
                <div className="dialog-body">
                  <Notice tone="info" testId="publish-needs-approval">
                    <p>{t("publish.request.text")}</p>
                  </Notice>
                  {made === null ? <TextInputField label={t("publish.request.name")} value={name} onChange={setName} maxLength={200} /> : null}
                  <TextAreaField label={t("review.comment")} value={comment} onChange={setComment} maxLength={2000} rows={3} />
                  {error ? <PublishProblems error={error} changeset={made} entry={target.entry} /> : null}
                  {madeNotice}
                </div>
                <div className="dialog-actions">
                  <Button onPress={close} isDisabled={busy}>
                    {t("common.cancel")}
                  </Button>
                  <Button variant="primary" type="submit" isDisabled={busy || name.trim().length === 0} data-testid="publish-request-confirm">
                    {busy ? t("publish.request.sending") : made !== null && error !== null ? t("publish.request.retry") : t("changeset.requestReview")}
                  </Button>
                </div>
              </form>
            ) : step.kind === "leased" ? (
              <>
                <Heading slot="title" className="dialog-title">
                  {t("publish.request.title", { title })}
                </Heading>
                <div className="dialog-body">
                  <Notice tone="warning" role="alert" testId="publish-request-leased" title={t("publish.request.leasedTitle")}>
                    {step.warnings.map((w, i) => (
                      <p key={i}>{w}</p>
                    ))}
                    <p>{t("publish.request.leasedText")}</p>
                  </Notice>
                </div>
                <div className="dialog-actions">
                  <Button onPress={cancelLeased} isDisabled={busy}>
                    {t("common.cancel")}
                  </Button>
                  <Button variant="primary" onPress={() => requestReview(true)} isDisabled={busy} data-testid="publish-request-anyway">
                    {busy ? t("publish.request.sending") : t("publish.request.moveAnyway")}
                  </Button>
                </div>
              </>
            ) : (
              <>
                <Heading slot="title" className="dialog-title">
                  {t("publish.entry.title", { title })}
                </Heading>
                <div className="dialog-body">
                  {step.kind === "checking" ? <Loading label={t("publish.checking")} /> : null}
                  {rechecked && step.kind === "ready" ? (
                    <Notice tone="info" role="status" testId="publish-rechecked">
                      <p>{t("publish.rechecked")}</p>
                    </Notice>
                  ) : null}
                  {shown ? (
                    nothing ? (
                      <p data-testid="publish-nothing">{t("publish.entry.nothing")}</p>
                    ) : (
                      <dl className="publish-facts" data-testid="publish-facts">
                        {locales.length > 0 || invariant ? (
                          <>
                            <dt>{t("publish.entry.locales")}</dt>
                            <dd>{i18n.list([...locales, ...(invariant ? [t("review.part.invariant")] : [])])}</dd>
                          </>
                        ) : null}
                        <dt>{t("publish.entry.fields")}</dt>
                        <dd data-testid="publish-fields">{fields.length > 0 ? i18n.list(fields) : t("publish.entry.noFields")}</dd>
                        {(shown.published?.routes.length ?? 0) > 0 ? (
                          <>
                            <dt>{t("publish.entry.address")}</dt>
                            <dd className="mono">{shown.published!.routes.map((r) => r.path).join(", ")}</dd>
                          </>
                        ) : null}
                      </dl>
                    )
                  ) : null}
                  {step.kind === "refused" ? (
                    <PublishProblems error={step.error} changeset={null} entry={target.entry} />
                  ) : null}
                  {error ? <ProblemNotice error={error} /> : null}
                </div>
                <div className="dialog-actions">
                  <Button onPress={close} isDisabled={step.kind === "publishing"}>
                    {step.kind === "refused" ? t("common.close") : t("common.cancel")}
                  </Button>
                  {shown && !nothing ? (
                    <Button variant="primary" icon="check" onPress={publish} isDisabled={step.kind === "publishing"} data-testid="publish-confirm">
                      {step.kind === "publishing" ? t("publish.publishing") : t("publish.now")}
                    </Button>
                  ) : null}
                </div>
              </>
            )
          }
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
