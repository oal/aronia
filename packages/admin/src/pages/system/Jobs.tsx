// System › Jobs (docs/spec/13-admin.md#system): every job with its schedule and last run, "Run now", a job's input
// written as JSON and checked by the core's dry run, and a destructive job's run behind a confirmation and the step-up
// the core asks a session for (as approving does). A job's page lists its runs and follows the newest while it runs.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect, useRef, useState } from "react";
import { isAroniaError, type JsonValue } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccess, useApp } from "../../app.js";
import { BarAction, DocumentPage, DocumentPart, EmptyDocument, Read } from "../../components/DocumentPage.js";
import { ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, Notice, RelativeTime, TextAreaField, type Tone } from "../../components/ui.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import { keepIntent, takeKept } from "../../model/intents.js";
import { actorName } from "../../model/review.js";
import { useAutoNavigate } from "../../navigation.js";
import { stepUpLink, stepUpWithResume, useResume } from "../../stepUp.js";
import { JsonText, NoTabAccess, useSystemTrail } from "./System.js";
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

export function saveRunIntent(owner: string | null, job: string, input: string, now?: number): RunIntent {
  return keepIntent("run", owner, { job, input }, now);
}

/** The stored intent the nonce names, `user`'s own and still recent; cleared either way, so a nonce runs a job at most once. */
export function takeRunIntent(user: string | null, nonce: string, now?: number): RunIntent | null {
  const kept = takeKept("run", user, nonce, now);
  if (kept === null || typeof kept["job"] !== "string") return null;
  return { job: kept["job"], input: typeof kept["input"] === "string" ? kept["input"] : "", nonce, at: kept.at };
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
  const trail = useSystemTrail("jobs");
  const jobs = useQuery({ queryKey: ["jobs"], queryFn: () => api.call("jobs.list"), retry: false });
  const [running, setRunning] = useState<Job | null>(null);
  const [queued, setQueued] = useState<JobRun | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const navigate = useAutoNavigate();
  const client = useQueryClient();
  // Back from the step-up page: run once what this tab asked to run.
  const [resumed, setResumed] = useState<RunIntent | null>(null);
  useResume(resume, true, (nonce, user) => {
    void navigate({ to: "/system/jobs", search: {}, replace: true });
    const intent = takeRunIntent(user, nonce);
    if (intent === null) return false;
    setResumed(intent);
    const parsed = parseInput(intent.input);
    api
      .call("jobs.run", { job: intent.job, allowDestructive: true, ...(parsed.value !== undefined ? { input: parsed.value } : {}) })
      .then(async (run) => {
        setQueued(run);
        await client.invalidateQueries({ queryKey: ["jobs"] });
      })
      .catch((err: unknown) => setProblem(err));
    return true;
  });
  if (access.data !== undefined && !access.data.permissions.includes("jobs.run")) return <NoTabAccess page="jobs" />;
  return (
    <DocumentPage title={t("system.tab.jobs")} trail={trail} lede={t("jobs.lede")} problem={problem}>
      {queued ? <QueuedNotice run={queued} resumed={resumed !== null} /> : null}
      <Read query={jobs}>
        {(data) => (
          <>
            {data.restored ? (
              <Notice tone="warning" title={t("jobs.restoredTitle")} testId="jobs-restored">
                <p>{t("jobs.restoredText")}</p>
              </Notice>
            ) : null}
            {!data.schedulerOn ? (
              <Notice tone="info" title={t("jobs.schedulerOffTitle")} testId="jobs-scheduler-off">
                <p>{t("jobs.schedulerOffText")}</p>
              </Notice>
            ) : null}
            {data.items.length === 0 ? (
              <EmptyDocument icon="clock" title={t("jobs.empty")} />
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
                    {data.items.map((job) => (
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
      </Read>
      <RunDialog
        job={running}
        onClose={() => setRunning(null)}
        onQueued={(run) => {
          setRunning(null);
          setResumed(null);
          setQueued(run);
        }}
      />
    </DocumentPage>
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
  const { api, session, navigate: go } = useApp();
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
        .catch((err: unknown) => live && setChecked(stepUpLink(err) !== null ? null : err));
    }, 400);
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [job, input, api, parsed.error]);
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
        const stepUp = stepUpLink(err);
        if (stepUp !== null) {
          const intent = saveRunIntent(session.info?.user.id ?? null, job.name, input);
          go(stepUpWithResume(stepUp, intent.nonce, window.location.origin));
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
  const trail = useSystemTrail("jobs", true);
  if (access.data !== undefined && !access.data.permissions.includes("jobs.run")) return <NoTabAccess page="jobs" />;
  const j = job.data?.job ?? null;
  return (
    <DocumentPage
      title={name}
      trail={trail}
      mark={j?.destructive ? <Badge tone="danger">{t("jobs.destructive")}</Badge> : null}
      lede={j?.description}
      action={j ? <BarAction icon="play" danger={j.destructive} label={t("jobs.runNow")} onPress={() => setRunning(true)} testId="job-run" /> : null}
    >
      {queued ? <QueuedNotice run={queued} resumed={false} /> : null}
      <Read query={job}>{({ job: j, runs }) => <JobFacts job={j} runs={runs} />}</Read>
      <RunDialog
        job={running ? j : null}
        onClose={() => setRunning(false)}
        onQueued={(run) => {
          setRunning(false);
          setQueued(run);
          void job.refetch();
        }}
      />
    </DocumentPage>
  );
}

/** What a job is set to, and its runs. */
function JobFacts({ job: j, runs }: { job: Job; runs: readonly JobRun[] }) {
  const i18n = useI18n();
  const { t } = i18n;
  return (
    <>
      <div className="card">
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
      <DocumentPart id="runs-heading" title={t("jobs.runs")} bare>
        {runs.length === 0 ? (
          <EmptyDocument icon="clock" title={t("jobs.neverRun")} />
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
                {runs.map((run) => (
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
      </DocumentPart>
    </>
  );
}
