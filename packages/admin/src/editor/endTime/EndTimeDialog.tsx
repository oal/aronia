// Sets, changes or cancels when an entry is taken off the site (docs/spec/13-admin.md#publishing), once it is live or in a changeset.
// The dry run of entries.setPublishUntil says whether it can, before the button works. Where the change needs approval it goes as
// publishing does: a changeset is made with the end time in it, and somebody is asked. That refusal hides what else is wrong, so a dry
// run of a publish of the time alone, which says all of it, is asked too. Holds no rule.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect, useRef, useState, type MouseEvent } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import { mayRun, useAccess, useApp } from "../../app.js";
import { ApproversLine } from "../../components/Approvers.js";
import { ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Button, Notice, TextAreaField } from "../../components/ui.js";
import { useLayerFor, useWorkingChangeset } from "../../components/WorkingIn.js";
import { confirmed, dryRun, dryRunOutdated } from "../../confirmation.js";
import { useI18n } from "../../i18n/i18n.js";
import { endRefusal, refusesEnd } from "../../model/endTime.js";
import { sameId } from "../../model/review.js";
import { ScheduleFields } from "../../pages/changeset/ScheduleFields.js";
import { formatHere } from "../../pages/changeset/zones.js";
import { mayPass, SharedMove } from "../publish/sharedMove.js";
import type { Released } from "../PublishEntry.js";
import type { EditorTarget } from "../session.js";
import { EndRefusal } from "./EndRefusal.js";
import { EndLanguages, EndProblemNotice, useEndTime, type EndScope } from "./EndTimeFields.js";

/** What is asked for: a time for what has none, or another or none for the whole entry's (`locale` null) or a language's. */
export type EndAsk = { kind: "set" } | { kind: "change" | "cancel"; locale: string | null; at: string };

type Check = { state: "none" } | { state: "checking" } | { state: "ready"; token: string | null } | { state: "refused"; error: unknown };

const isApproval = (error: unknown) => isAroniaError(error) && error.reason === "approvalRequired";

/** How long the fields rest before the core is asked. */
const SETTLES_MS = 300;

const TITLE_MAX = 200;

export function EndTimeDialog({
  ask,
  target,
  title,
  scope,
  onClose,
  onDone,
  onAsked,
  onFollow,
}: {
  ask: EndAsk;
  target: EditorTarget;
  title: string;
  scope: EndScope;
  onClose: () => void;
  /** It is changed: what to say of it. */
  onDone: (message: string) => void;
  /** It waits for approval, in a changeset made for it. */
  onAsked: (released: Released) => void;
  /** A link in the dialog was followed, which closed it: where to. */
  onFollow?: (to: URL) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess().data;
  const client = useQueryClient();
  const end = useEndTime(scope);
  const cancels = ask.kind === "cancel";
  const act = cancels ? "cancel" : "set";
  useEffect(() => {
    end.start();
    end.setOn(true);
    if (ask.kind === "change") end.when.start(Date.parse(ask.at) > Date.now() ? ask.at : null);
    // Once, as it opens.
  }, []);
  const locales = ask.kind === "set" ? (end.value?.locales ?? null) : ask.locale === null ? null : [ask.locale];
  const at = cancels ? null : (end.value?.at ?? null);
  const problem = cancels ? null : end.problem(null);
  // Another time than it has, or there is nothing to save.
  const same = ask.kind === "change" && at !== null && Date.parse(at) === Date.parse(ask.at);
  const settled = (cancels || at !== null) && problem === null && !same;

  // Where it goes, as the dialog says it. The changeset may be sent while this is open: nothing goes elsewhere before the person has read so.
  const [layer, setLayer] = useState(target.changeset);
  const [moved, setMoved] = useState(false);
  const layerFor = useLayerFor();
  const { data: changeset } = useWorkingChangeset();
  const isApproved = layer !== null && sameId(changeset?.id ?? null, layer) && changeset?.state === "approved";
  const inputFor = (changeset: string | null) => ({ entry: target.entry, publishUntil: at, ...(locales ? { locales: [...locales] } : {}), ...(changeset ? { changeset } : { target: "shared" }) });

  const [check, setCheck] = useState<Check>({ state: "none" });
  const [again, setAgain] = useState(0);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [comment, setComment] = useState("");
  const move = useRef(new SharedMove(api));
  const key = settled ? JSON.stringify(inputFor(layer)) : null;
  /** Why the time is refused whoever approves it; null where nothing says so. */
  const stops = async (): Promise<unknown> => {
    if (at === null || !mayRun(access, "entries.publish")) return null;
    // Only the time: no part of the draft but the languages' own, which can't be left out.
    return dryRun(api, "entries.publish", { entry: target.entry, with: [], locales: [...(locales ?? [])], invariant: false, publishUntil: at }).then(
      () => null,
      (error: unknown) => (refusesEnd(error, true) ? error : null),
    );
  };
  useEffect(() => {
    setError(null);
    if (key === null) return setCheck({ state: "none" });
    let live = true;
    setCheck({ state: "checking" });
    const timer = setTimeout(
      () => {
        dryRun(api, "entries.setPublishUntil", inputFor(layer)).then(
          ({ token }) => (live ? setCheck({ state: "ready", token }) : undefined),
          async (refused: unknown) => {
            const stopped = layer === null && isApproval(refused) ? await stops() : null;
            if (live) setCheck({ state: "refused", error: stopped ?? refused });
          },
        );
      },
      cancels ? 0 : SETTLES_MS,
    );
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [key, again]);

  const mayAsk = mayRun(access, "changesets.create") && mayRun(access, "changesets.requestReview");
  const needsApproval = check.state === "refused" && layer === null && isApproval(check.error);
  const isStopped = check.state === "refused" && (!needsApproval || endRefusal(check.error) !== null);
  const canAsk = needsApproval && !isStopped && mayAsk;
  const approvers = useQuery({
    queryKey: ["entries", "approvers", [target.entry]],
    queryFn: () => api.call("entries.approvers", { entries: [target.entry] }),
    enabled: canAsk && mayRun(access, "entries.approvers"),
    retry: false,
  });

  const save = async (token: string | null) => {
    const now = await layerFor(layer, target.entry);
    if (!sameId(now, layer)) {
      setLayer(now);
      setMoved(true);
      return;
    }
    try {
      await api.call("entries.setPublishUntil", inputFor(layer), confirmed(token));
    } catch (refused) {
      if (!dryRunOutdated(refused)) throw refused;
      return setAgain((n) => n + 1);
    }
    onDone(cancels ? t("end.done.cancelled", { title }) : t("end.done.set", { title, when: formatHere(at!, i18n.lang) }));
    await refreshAfterChange(client, layer);
  };
  const askFor = async () => {
    const name = t(cancels ? "end.request.cancel" : "end.request.set", { title }).slice(0, TITLE_MAX);
    try {
      await move.current.run([], name, { kind: "review", comment: comment.trim() }, false, { entry: target.entry, at, locales });
    } catch (refused) {
      // Refused, the request has nothing anybody can approve: it goes again. Without an answer it may have been sent.
      if (!mayPass(refused)) await drop();
      throw refused;
    }
    const changeset = move.current.changeset!;
    onAsked({ kind: "asked", entries: [], changeset });
    await refreshAfterChange(client, changeset.id);
  };
  const drop = async () => {
    const id = await move.current.dropIfEmpty();
    if (id !== null) void refreshAfterChange(client, id);
  };
  const main = () => {
    if (busy || !(check.state === "ready" || canAsk)) return;
    setBusy(true);
    setError(null);
    (check.state === "ready" ? save(check.token) : askFor()).catch((refused: unknown) => setError(refused)).finally(() => setBusy(false));
  };
  const close = () => {
    onClose();
    void drop();
  };
  // As in the publish dialog: a link followed goes under the dialog, which would hide where it leads.
  const onLink = (event: MouseEvent) => {
    const link = event.target instanceof Element ? event.target.closest("a") : null;
    if (link === null || busy || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    const to = new URL(link.href);
    // The request itself stays when it is what they go to.
    if (move.current.changeset !== null && to.pathname.endsWith(move.current.changeset.id)) onClose();
    else close();
    onFollow?.(to);
  };
  const made = move.current.changeset;
  const language = ask.kind !== "set" && ask.locale !== null ? i18n.languageName(ask.locale, true) : null;
  const named = language === null ? title : t("sent.titleIn", { title, language });
  return (
    <ModalOverlay className="modal-overlay" isOpen onOpenChange={(open) => (open || busy ? undefined : close())} isDismissable={!busy} isKeyboardDismissDisabled={busy}>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="end-dialog">
          <form
            className="publish-dialog"
            onClick={onLink}
            onSubmit={(event) => {
              event.preventDefault();
              main();
            }}
          >
            <Heading slot="title" className="dialog-title">
              {t(cancels ? "end.cancel.title" : ask.kind === "change" ? "end.change.title" : "end.set.title", { title: named })}
            </Heading>
            <div className="dialog-body">
              {moved ? (
                <Notice tone="warning" role="alert" testId="end-moved">
                  <p>{t("end.moved")}</p>
                </Notice>
              ) : null}
              {cancels ? (
                <p>{t("end.cancel.text", { when: formatHere(ask.at, i18n.lang) })}</p>
              ) : (
                <>
                  <ScheduleFields when={end.when} id="end" />
                  {ask.kind === "set" ? <EndLanguages end={end} scope={scope} isDisabled={busy} /> : null}
                  <p className="muted">{t("end.notDeleted")}</p>
                  <EndProblemNotice end={end} />
                </>
              )}
              {layer !== null ? <p className="muted">{t("end.inRequest")}</p> : null}
              {isApproved ? (
                <Notice tone="warning" role="status" testId="end-drops-approval">
                  <p>{t("end.inRequest.approved")}</p>
                </Notice>
              ) : null}
              {needsApproval ? (
                <>
                  <Notice tone="info" testId="end-needs-approval">
                    <p>{t(mayAsk ? "end.needsApproval" : "end.needsApproval.cannot")}</p>
                  </Notice>
                  {canAsk ? (
                    <>
                      <ApproversLine approvers={approvers.isError ? null : approvers.data?.approvers} />
                      <TextAreaField label={t("publish.request.message")} value={comment} onChange={setComment} maxLength={2000} rows={3} />
                    </>
                  ) : null}
                </>
              ) : null}
              {check.state === "refused" && isStopped ? <EndRefusal error={check.error} title={named} changeset={layer} act={act} /> : null}
              {error === null ? null : isAroniaError(error) ? <EndRefusal error={error} title={named} changeset={layer} act={act} /> : <ProblemNotice error={error} />}
              {error !== null && made !== null ? (
                <p>
                  {i18n.rich("end.made", {
                    request: (
                      <Link to="/changesets/$id" params={{ id: made.id }} search={{}} className="text-link">
                        {made.title}
                      </Link>
                    ),
                  })}
                </p>
              ) : null}
            </div>
            <div className="dialog-actions">
              <Button onPress={close} isDisabled={busy}>
                {t(cancels ? "end.cancel.keep" : "common.cancel")}
              </Button>
              <Button variant="primary" type="submit" isDisabled={busy || !(check.state === "ready" || canAsk)} data-testid="end-confirm">
                {t(busy ? "end.saving" : needsApproval ? "publish.request.confirm" : cancels ? "end.cancel.confirm" : "end.set.confirm")}
              </Button>
            </div>
          </form>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
