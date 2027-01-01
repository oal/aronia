import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { showsSystem, useAccess, useApp } from "../app.js";
import { BarAction, DocumentPage, Read } from "../components/DocumentPage.js";
import { Badge, Notice, type Tone } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { keepIntent, takeKept } from "../model/intents.js";
import { useAutoNavigate } from "../navigation.js";
import { stepUpLink, stepUpWithResume, useResume } from "../stepUp.js";

type Step = AuthoringResult<"schema.plan">["plan"]["steps"][number];

/** A schema plan step's classification: what a reviewer weighs. */
export function stepTags(step: Step): { key: PlainKey; tone: Tone; className: string }[] {
  const tags: { key: PlainKey; tone: Tone; className: string }[] = [];
  if (step.destructive) tags.push({ key: "plan.tag.destructive", tone: "danger", className: "badge-destructive" });
  if (!step.consumerSafe) tags.push({ key: "plan.tag.breaking", tone: "warning", className: "badge-breaking" });
  if (step.expandCompatible) tags.push({ key: "plan.tag.expand", tone: "success", className: "badge-expand-compatible" });
  if (step.supported === false) tags.push({ key: "plan.tag.unsupported", tone: "danger", className: "badge-unsupported" });
  return tags;
}

/** The approval page of a schema plan (/admin/schema/plans/{hash}, a link the command line gives): its steps, what they affect, approve with step-up. */
export function SchemaPlan({ hash, resume = null }: { hash: string; resume?: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, session, navigate: go } = useApp();
  const navigate = useAutoNavigate();
  const client = useQueryClient();
  const access = useAccess();
  const plan = useQuery({ queryKey: ["schema", "plan"], queryFn: () => api.call("schema.plan") });
  const [problem, setProblem] = useState<unknown>(null);
  const [done, setDone] = useState(false);
  const approve = useMutation({
    mutationFn: () => api.call("schema.approve", { planHash: hash }),
    onSuccess: async () => {
      setProblem(null);
      setDone(true);
      await client.invalidateQueries({ queryKey: ["schema"] });
    },
    onError: (error) => {
      const stepUp = stepUpLink(error);
      if (stepUp !== null) {
        const { nonce } = keepIntent("plan", session.info?.user.id ?? null, { hash });
        go(stepUpWithResume(stepUp, nonce, window.location.origin, `/admin/schema/plans/${encodeURIComponent(hash)}`));
        return;
      }
      setProblem(error);
    },
  });

  const waits = plan.data !== undefined && !plan.data.upToDate && !plan.data.approved && plan.data.planHash === hash;
  // Back from the step-up page: approve once, only the plan this tab asked to approve, while it is still the one that waits.
  useResume(resume, plan.data !== undefined && !plan.isFetching, (nonce, user) => {
    void navigate({ to: "/schema/plans/$hash", params: { hash }, search: {}, replace: true });
    if (takeKept("plan", user, nonce)?.["hash"] !== hash) return false;
    if (waits) approve.mutate();
    return true;
  });
  return (
    <DocumentPage
      title={t("plan.title")}
      trail={[{ label: t("nav.system"), to: showsSystem(access.data) ? "/system" : undefined }]}
      lede={waits ? t("plan.lede") : null}
      action={waits ? <BarAction label={approve.isPending ? t("review.approving") : t("plan.approve")} short={t("plan.approveShort")} onPress={() => approve.mutate()} isDisabled={approve.isPending} /> : null}
      said={done ? t("plan.done") : null}
      problem={problem}
    >
      <Read query={plan}>{(current) => <Plan current={current} hash={hash} />}</Read>
    </DocumentPage>
  );
}

/** What the plan does, and whether it is still the one to approve. */
function Plan({ current, hash }: { current: AuthoringResult<"schema.plan">; hash: string }) {
  const i18n = useI18n();
  const { t } = i18n;
  const stale = current.planHash !== hash;
  return (
    <>
      {current.upToDate ? (
        <Notice tone="success">
          <p>{t("plan.upToDate")}</p>
        </Notice>
      ) : null}
      {stale && !current.upToDate ? (
        <Notice tone="warning" role="alert" title={t("plan.stale.title")}>
          <p>{i18n.rich("plan.stale.text", { current: <code>{current.planHash}</code> })}</p>
        </Notice>
      ) : null}
      {current.approved && !stale ? (
        <Notice tone="success">
          <p>{t("plan.approved")}</p>
        </Notice>
      ) : null}
      <ol className="steps">
        {current.plan.steps.map((step, i) => (
          <li key={i} className={`card step${step.destructive ? " step-destructive" : ""}`}>
            <p className="step-description">{step.description}</p>
            <p className="step-tags">
              {stepTags(step).map((tag) => (
                <Badge key={tag.key} tone={tag.tone} className={tag.className}>
                  {t(tag.key)}
                </Badge>
              ))}
            </p>
            {step.affectedCount ? (
              <p className="step-affects">
                {t("plan.affects", { count: step.affectedCount })}
                {step.affected && step.affected.length > 0 ? `: ${step.affected.slice(0, 10).join(", ")}${step.affected.length > 10 ? ", …" : ""}` : ""}
              </p>
            ) : null}
          </li>
        ))}
      </ol>
      {/* For whoever checks it against what the command line printed. */}
      <p className="hash-line">
        {current.plan.fromHash
          ? i18n.rich("plan.hashesFrom", { hash: <code>{hash}</code>, from: <code>{current.plan.fromHash}</code>, to: <code>{current.plan.toHash}</code> })
          : i18n.rich("plan.hashes", { hash: <code>{hash}</code>, to: <code>{current.plan.toHash}</code> })}
      </p>
    </>
  );
}
