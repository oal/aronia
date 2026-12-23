// System › Jobs (docs/spec/13-admin.md#system): every job with its schedule and last run, "Run now", a job's input
// written as JSON and checked by the core's dry run, and a destructive job's run behind a confirmation and the step-up
// the core asks a session for (as approving does). A job's page lists its runs and follows the newest while it runs.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useRef, useState } from "react";
import { isAroniaError, type JsonValue } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccess, useApp } from "../../app.js";
import { useBreadcrumbs } from "../../components/frame.js";
import { describeProblem } from "../../api.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, EmptyState, Notice, RelativeTime, TextAreaField, type Tone } from "../../components/ui.js";
import { useDocumentTitle, useI18n, type I18n } from "../../i18n/i18n.js";
import { RUN_INTENT_KEY } from "../../model/intents.js";
import { actorName } from "../../model/review.js";
import { stepUpWithResume } from "../ChangesetReview.js";
import { JsonText, NoTabAccess } from "./System.js";
import { SystemDialog } from "./Webhooks.js";

export type Job = AuthoringResult<"jobs.list">["items"][number];
export type JobRun = AuthoringResult<"jobs.getRun">;

const RUN_TONES: { [state: string]: Tone } = { queued: "accent", running: "accent", succeeded: "success", failed: "danger" };

/** A run's state in words. */
export function runState(state: string, { t }: Pick<I18n, "t">): string {
  switch (state) {
    case "queued":
      return t("jobs.run.queued");
    case "running":
      return t("jobs.run.running");
    case "succeeded":
      return t("jobs.run.succeeded");
    case "failed":
      return t("jobs.run.failed");
    default:
      return state;
  }
}

export function RunBadge({ state }: { state: string }) {
  const i18n = useI18n();
  return <Badge tone={RUN_TONES[state] ?? "neutral"}>{runState(state, i18n)}</Badge>;
}

// A destructive run that went to the step-up page: this tab remembers which job and input; the URL carries a nonce only.
interface RunIntent {
  job: string;
  input: string;
  nonce: string;
  at: number;
}

const INTENT_LIFETIME_MS = 15 * 60_000;

function newNonce(): string {
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

export function saveRunIntent(job: string, input: string, now: number = Date.now()): RunIntent {
  const intent: RunIntent = { job, input, nonce: newNonce(), at: now };
  try {
    sessionStorage.setItem(RUN_INTENT_KEY, JSON.stringify(intent));
  } catch {
    // Without storage the person runs it again by hand after stepping up.
  }
  return intent;
}

/** The stored intent the nonce names, still recent; cleared either way, so a nonce runs a job at most once. */
export function takeRunIntent(nonce: string, now: number = Date.now()): RunIntent | null {
  let stored: unknown = null;
  try {
    const text = sessionStorage.getItem(RUN_INTENT_KEY);
    sessionStorage.removeItem(RUN_INTENT_KEY);
    stored = text ? JSON.parse(text) : null;
  } catch {
    return null;
  }
  if (typeof stored !== "object" || stored === null) return null;
  const o = stored as Record<string, unknown>;
  if (o["nonce"] !== nonce || typeof o["job"] !== "string" || typeof o["at"] !== "number") return null;
  if (now - o["at"] > INTENT_LIFETIME_MS || o["at"] > now + 60_000) return null;
  return { job: o["job"], input: typeof o["input"] === "string" ? o["input"] : "", nonce, at: o["at"] };
}

/** The input text as JSON: undefined when empty, or why it isn't JSON. */
export function parseInput(text: string): { value: JsonValue | undefined; error: boolean } {
  if (text.trim().length === 0) return { value: undefined, error: false };
  try {
    return { value: JSON.parse(text) as JsonValue, error: false };
  } catch {
    return { value: undefined, error: true };
  }
}

function hasInput(job: Pick<Job, "inputSchema">): boolean {
  return job.inputSchema !== null && job.inputSchema !== undefined;
}

export function JobsPage({ resume }: { resume: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  useDocumentTitle(t("system.tab.jobs"));
  const jobs = useQuery({ queryKey: ["jobs"], queryFn: () => api.call("jobs.list"), retry: false });
  const [running, setRunning] = useState<Job | null>(null);
  const [queued, setQueued] = useState<JobRun | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const navigate = useNavigate();
  const client = useQueryClient();
  // Back from the step-up page: run once what this tab asked to run.
  const [resumed, setResumed] = useState<RunIntent | null>(null);
  const took = useRef(false);
  useEffect(() => {
    if (resume === null || took.current) return;
    took.current = true;
    void navigate({ to: "/system/jobs", search: {}, replace: true });
    const intent = takeRunIntent(resume);
    if (intent === null) return;
    setResumed(intent);
    const parsed = parseInput(intent.input);
    api
      .call("jobs.run", { job: intent.job, allowDestructive: true, ...(parsed.value !== undefined ? { input: parsed.value } : {}) })
      .then(async (run) => {
        setQueued(run);
        await client.invalidateQueries({ queryKey: ["jobs"] });
      })
      .catch((err: unknown) => setProblem(err));
  }, [resume, navigate, api, client]);
  if (access.data !== undefined && !access.data.permissions.includes("jobs.run")) return <NoTabAccess />;
  return (
    <section className="system-tab" aria-labelledby="jobs-heading">
      <h2 id="jobs-heading" className="section-title">
        {t("system.tab.jobs")}
      </h2>
      <p className="section-text">{t("jobs.lede")}</p>
      {queued ? <QueuedNotice run={queued} resumed={resumed !== null} /> : null}
      {problem ? <ProblemNotice error={problem} /> : null}
      {jobs.isPending ? (
        <Loading label={t("common.loading")} />
      ) : jobs.isError ? (
        <ProblemNotice error={jobs.error} />
      ) : (
        <>
          {jobs.data.restored ? (
            <Notice tone="warning" title={t("jobs.restoredTitle")} testId="jobs-restored">
              <p>{t("jobs.restoredText")}</p>
            </Notice>
          ) : null}
          {!jobs.data.schedulerOn ? (
            <Notice tone="info" title={t("jobs.schedulerOffTitle")} testId="jobs-scheduler-off">
              <p>{t("jobs.schedulerOffText")}</p>
            </Notice>
          ) : null}
          {jobs.data.items.length === 0 ? (
            <div className="card">
              <EmptyState icon="clock" title={t("jobs.empty")} />
            </div>
          ) : (
            <div className="table-card">
              <table className="list system-table" data-testid="job-list">
                <caption className="visually-hidden">{t("jobs.caption")}</caption>
                <thead>
                  <tr>
                    <th scope="col">{t("jobs.col.job")}</th>
                    <th scope="col">{t("jobs.col.schedule")}</th>
                    <th scope="col">{t("jobs.col.lastRun")}</th>
                    <th scope="col">
                      <span className="visually-hidden">{t("webhooks.col.actions")}</span>
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {jobs.data.items.map((job) => (
                    <tr key={job.name} data-job={job.name}>
                      <th scope="row">
                        <Link to="/system/jobs/$name" params={{ name: job.name }} className="cell-title">
                          {job.name}
                        </Link>
                        <span className="cell-detail">{job.description}</span>
                        {job.destructive ? (
                          <Badge tone="danger" className="badge-inline">
                            {t("jobs.destructive")}
                          </Badge>
                        ) : null}
                      </th>
                      <td data-label={t("jobs.col.schedule")} className="cell-muted">
                        {job.schedule ? <code>{job.schedule}</code> : t("jobs.byHand")}
                        {job.nextRunAt ? (
                          <span className="cell-detail">
                            {t("jobs.next")} <RelativeTime value={job.nextRunAt} />
                          </span>
                        ) : null}
                      </td>
                      <td data-label={t("jobs.col.lastRun")}>
                        {job.lastRun ? (
                          <>
                            <RunBadge state={job.lastRun.state} />
                            <span className="cell-detail">
                              <RelativeTime value={job.lastRun.finishedAt ?? job.lastRun.startedAt ?? job.lastRun.createdAt} />
                            </span>
                          </>
                        ) : (
                          <span className="cell-muted">{t("jobs.neverRun")}</span>
                        )}
                      </td>
                      <td className="cell-actions">
                        <Button
                          size="sm"
                          icon="play"
                          variant={job.destructive ? "danger" : "secondary"}
                          onPress={() => {
                            setProblem(null);
                            setRunning(job);
                          }}
                          aria-label={t("jobs.runFor", { job: job.name })}
                          data-testid="job-run"
                        >
                          {t("jobs.runNow")}
                        </Button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </>
      )}
      <RunDialog
        job={running}
        onClose={() => setRunning(null)}
        onQueued={(run) => {
          setRunning(null);
          setResumed(null);
          setQueued(run);
        }}
      />
    </section>
  );
}

/** "Queued": the run, with a link to the job's page where it can be followed. */
function QueuedNotice({ run, resumed }: { run: JobRun; resumed: boolean }) {
  const { t } = useI18n();
  return (
    <Notice tone="success" title={resumed ? t("jobs.queuedAfterStepUp", { job: run.job }) : t("jobs.queued", { job: run.job })} testId="job-queued" role="status">
      <p>
        <Link to="/system/jobs/$name" params={{ name: run.job }}>
          {t("jobs.followRun")}
        </Link>
      </p>
    </Notice>
  );
}

/**
 * Runs a job: its input as JSON (checked by the core's dry run as the person types) when it takes one, and for a
 * destructive job what it removes said first. A session without a recent step-up is sent to confirm it's them, and the
 * run goes on when they come back.
 */
export function RunDialog({ job, onClose, onQueued }: { job: Job | null; onClose: () => void; onQueued: (run: JobRun) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, navigate: go } = useApp();
  const client = useQueryClient();
  const [input, setInput] = useState("");
  const [checked, setChecked] = useState<unknown>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const touched = useRef(false);
  useEffect(() => {
    setInput(job && job.inputRequired ? "{\n  \n}" : "");
    setChecked(null);
    setError(null);
    touched.current = false;
  }, [job]);
  const parsed = parseInput(input);
  // The dry run as the person types: the core checks the input against the job's schema.
  useEffect(() => {
    if (!job || !hasInput(job) || !touched.current || parsed.error) return;
    let live = true;
    const timer = setTimeout(() => {
      api
        .call("jobs.run", { job: job.name, ...(job.destructive ? { allowDestructive: true } : {}), ...(parsed.value !== undefined ? { input: parsed.value } : {}) }, { dryRun: true })
        .then(() => live && setChecked(null))
        // A step-up is asked for when it runs; it says nothing about the input.
        .catch((err: unknown) => live && setChecked(isAroniaError(err) && err.reason === "stepUpRequired" ? null : err));
    }, 400);
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [job, input, api, parsed.error, parsed.value]);
  if (job === null) return <SystemDialog isOpen={false} onClose={onClose} busy={false} testId="job-dialog" title="" actions={null}>{null}</SystemDialog>;
  const run = () => {
    setBusy(true);
    setError(null);
    api
      .call("jobs.run", { job: job.name, ...(job.destructive ? { allowDestructive: true } : {}), ...(parsed.value !== undefined ? { input: parsed.value } : {}) })
      .then(async (queued) => {
        await client.invalidateQueries({ queryKey: ["jobs"] });
        onQueued(queued);
      })
      .catch((err: unknown) => {
        const view = describeProblem(err, i18n);
        if (isAroniaError(err, "refused") && err.reason === "stepUpRequired" && view.stepUp) {
          const intent = saveRunIntent(job.name, input);
          go(stepUpWithResume(view.stepUp, intent.nonce, window.location.origin));
          return;
        }
        setError(err);
      })
      .finally(() => setBusy(false));
  };
  const inputError = parsed.error ? t("system.syntax.json") : isAroniaError(checked) ? (checked.fieldErrors[0] ? `${checked.fieldErrors[0].pointer || "/"} ${checked.fieldErrors[0].message}` : (checked.detail ?? checked.title)) : undefined;
  return (
    <SystemDialog
      isOpen
      onClose={onClose}
      busy={busy}
      testId="job-dialog"
      alert={job.destructive}
      wide={hasInput(job)}
      title={job.destructive ? t("jobs.runDestructiveTitle", { job: job.name }) : t("jobs.runTitle", { job: job.name })}
      actions={
        <>
          <Button onPress={onClose} isDisabled={busy}>
            {t("common.cancel")}
          </Button>
          <Button variant={job.destructive ? "danger" : "primary"} icon="play" onPress={run} isDisabled={busy || parsed.error || (job.inputRequired && parsed.value === undefined)} data-testid="job-run-confirm">
            {busy ? t("jobs.starting") : job.destructive ? t("jobs.runDestructive") : t("jobs.runNow")}
          </Button>
        </>
      }
    >
      <p>{job.description}</p>
      {job.destructive ? (
        <Notice tone="warning" testId="job-destructive">
          <p>{t("jobs.destructiveText")}</p>
          <p className="notice-hint">{t("jobs.stepUpText")}</p>
        </Notice>
      ) : null}
      {hasInput(job) ? (
        <>
          <TextAreaField
            label={job.inputRequired ? t("jobs.input") : t("jobs.inputOptional")}
            value={input}
            onChange={(v) => {
              touched.current = true;
              setInput(v);
            }}
            rows={6}
            description={t("jobs.inputHint")}
            {...(inputError !== undefined ? { errorMessage: inputError } : {})}
          />
          <details className="system-more">
            <summary>{t("jobs.inputSchema")}</summary>
            <pre className="json-block" data-testid="job-schema">
              {JSON.stringify(job.inputSchema, null, 2)}
            </pre>
          </details>
        </>
      ) : null}
      {error ? <ProblemNotice error={error} /> : null}
    </SystemDialog>
  );
}

/** A job's page: what it is and does, Run now, and its runs, followed while one is queued or running. */
export function JobPage({ name }: { name: string }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const job = useQuery({
    queryKey: ["jobs", name],
    queryFn: () => api.call("jobs.get", { job: name, limit: 25 }),
    retry: false,
    refetchInterval: (query) => (query.state.data?.runs.some((r) => r.state === "queued" || r.state === "running") ? 2000 : false),
  });
  const [running, setRunning] = useState(false);
  const [queued, setQueued] = useState<JobRun | null>(null);
  useDocumentTitle(name);
  useBreadcrumbs([{ label: t("nav.system"), to: "/system" }, { label: name }]);
  if (access.data !== undefined && !access.data.permissions.includes("jobs.run")) return <NoTabAccess />;
  if (job.isPending) return <Loading label={t("common.loading")} />;
  if (job.isError) return <ProblemNotice error={job.error} />;
  const j = job.data.job;
  return (
    <div className="system-detail" data-testid="job-page">
      <div className="section-head-row">
        <h2 className="section-title">
          {j.name} {j.destructive ? <Badge tone="danger">{t("jobs.destructive")}</Badge> : null}
        </h2>
        <div className="section-actions">
          <Button variant={j.destructive ? "danger" : "primary"} icon="play" onPress={() => setRunning(true)} data-testid="job-run">
            {t("jobs.runNow")}
          </Button>
        </div>
      </div>
      {queued ? <QueuedNotice run={queued} resumed={false} /> : null}
      <div className="card">
        <p>{j.description}</p>
        <dl className="facts">
          <div>
            <dt>{t("jobs.col.schedule")}</dt>
            <dd>{j.schedule ? <code>{j.schedule}</code> : t("jobs.byHand")}</dd>
          </div>
          {j.nextRunAt ? (
            <div>
              <dt>{t("jobs.next")}</dt>
              <dd>
                <RelativeTime value={j.nextRunAt} />
              </dd>
            </div>
          ) : null}
          <div>
            <dt>{t("jobs.timeout")}</dt>
            <dd>{t("jobs.seconds", { count: j.timeoutSeconds })}</dd>
          </div>
          <div>
            <dt>{t("jobs.input")}</dt>
            <dd>{hasInput(j) ? (j.inputRequired ? t("jobs.takesInput") : t("jobs.takesOptionalInput")) : t("jobs.noInput")}</dd>
          </div>
        </dl>
      </div>
      <h3 className="section-title" id="runs-heading">
        {t("jobs.runs")}
      </h3>
      {job.data.runs.length === 0 ? (
        <div className="card">
          <EmptyState icon="clock" title={t("jobs.neverRun")} />
        </div>
      ) : (
        <div className="table-card">
          <table className="list system-table" data-testid="run-list" aria-labelledby="runs-heading">
            <thead>
              <tr>
                <th scope="col">{t("jobs.col.started")}</th>
                <th scope="col">{t("webhooks.col.state")}</th>
                <th scope="col">{t("jobs.col.outcome")}</th>
              </tr>
            </thead>
            <tbody>
              {job.data.runs.map((run) => (
                <tr key={run.id} data-run={run.id} data-state={run.state}>
                  <th scope="row">
                    <span className="cell-title-plain">
                      <RelativeTime value={run.startedAt ?? run.createdAt} />
                    </span>
                    <span className="cell-detail">
                      {run.trigger === "schedule" ? t("jobs.trigger.schedule") : run.actor ? t("jobs.trigger.by", { who: actorName(run.actor, i18n) }) : run.trigger}
                    </span>
                  </th>
                  <td data-label={t("webhooks.col.state")}>
                    <RunBadge state={run.state} />
                    {run.attempts > 1 ? <span className="cell-detail">{t("webhooks.attempts", { count: run.attempts })}</span> : null}
                  </td>
                  <td data-label={t("jobs.col.outcome")} className="cell-muted">
                    {run.error ? <span className="run-error">{run.error}</span> : null}
                    {run.result !== null ? <JsonText value={run.result} testId="run-result" /> : null}
                    {run.input !== null ? (
                      <span className="cell-detail">
                        {t("jobs.input")}: <JsonText value={run.input} />
                      </span>
                    ) : null}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      <RunDialog
        job={running ? j : null}
        onClose={() => setRunning(false)}
        onQueued={(run) => {
          setRunning(false);
          setQueued(run);
          void job.refetch();
        }}
      />
    </div>
  );
}
