// The drawer's Problems tab: what the last check found (`useEntryCheck`), each problem with the way to its field.
import { Link } from "@tanstack/react-router";
import { errorHint, errorText } from "../api.js";
import { CyclePages } from "../components/CyclePages.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { Icon } from "../components/icons.js";
import { NotLiveNotice } from "../components/NotLiveList.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, type FormModel, type TypeDef } from "../model/form.js";
import { topOf } from "../model/patch.js";
import { useEntryTitles } from "../pages/changeset/PublishProblems.js";
import type { Check, FoundProblem } from "./check.js";

export function ProblemsPanel({ check, model, type, changeset = null, onGo, onCheck }: { check: Check; model: FormModel; type: TypeDef; changeset?: string | null; onGo: (p: FoundProblem) => void; onCheck?: () => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const notLive = (check.state === "done" && check.notLive) || [];
  const titles = useEntryTitles(notLive.flatMap((item) => [item.entry, item.target]), changeset);
  const label = (p: FoundProblem): string | null => {
    const key = p.path ? topOf(p.path) : p.field;
    const def = key ? type.fields.find((f) => f.key === key) : undefined;
    return def ? fieldLabel(model, { type: type.key }, def, builtInLabel(t)) : null;
  };
  return (
    <section className="panel editor-problems" aria-labelledby="editor-problems-title" data-testid="problems-panel">
      <header className="panel-header">
        <h2 id="editor-problems-title" className="panel-title">
          {t("problems.title")}
        </h2>
        {check.state === "done" && check.problems.length > 0 ? <span className="panel-count">{i18n.number(check.problems.length)}</span> : null}
        {onCheck ? (
          <Button size="sm" className="problems-check" onPress={onCheck} isDisabled={check.state === "running"} data-testid="problems-check">
            {check.state === "done" ? t("problems.checkAgain") : t("problems.check")}
          </Button>
        ) : null}
      </header>
      <div className="panel-body">
        {check.state === "idle" ? <p className="muted">{t("problems.idle")}</p> : null}
        {check.state === "running" ? <Loading label={t("problems.running")} /> : null}
        {check.state === "done" && check.recheck === "running" ? <Loading label={t("problems.running")} /> : null}
        {check.state === "done" && check.recheck === "failed" ? (
          <Notice tone="warning" role="alert" testId="problems-recheck-failed">
            <p>{t("problems.recheckFailed")}</p>
            {onCheck ? (
              <Button size="sm" onPress={onCheck}>
                {t("preview.tryAgain")}
              </Button>
            ) : null}
          </Notice>
        ) : null}
        {check.state === "done" && check.other ? <ProblemNotice error={check.other} /> : null}
        {check.state === "done" && check.elsewhere ? (
          <Notice tone="warning" role="alert" testId="problems-elsewhere">
            <p>{t("problems.elsewhere")}</p>
            <Link to="/changesets/$id" params={{ id: check.elsewhere.changeset }} className="text-link" data-testid="problems-elsewhere-link">
              {t("problems.openChangeset")}
            </Link>
          </Notice>
        ) : null}
        {notLive.length > 0 ? <NotLiveNotice items={notLive} named={(id) => ({ title: titles.get(id)?.title ?? t("entry.untitled"), type: titles.get(id)?.type ?? null })} model={model} changeset={changeset} /> : null}
        {check.state === "done" && check.problems.length === 0 && notLive.length === 0 && !check.other && !check.elsewhere && check.recheck === undefined ? (
          <p className="problems-none">
            <Icon name="check" /> {t("problems.none")}
          </p>
        ) : null}
        {check.state === "done" && check.problems.length > 0 ? (
          <ul className="problems-list">
            {check.problems.map((p, i) => {
              const field = label(p);
              return (
                <li key={i} className="problem-item" data-code={p.error ? p.error.code : p.notice.code}>
                  {p.error ? (
                    <>
                      <p className="problem-message">{errorText(p.error, i18n, p.label)}</p>
                      {errorHint(p.error) ? <p className="notice-hint">{errorHint(p.error)}</p> : null}
                    </>
                  ) : (
                    <>
                      {p.notice.title !== p.notice.message ? <p className="problem-message">{p.notice.title}</p> : null}
                      <p className="problem-message">{p.notice.message}</p>
                      <CyclePages pages={p.notice.pages ?? []} changeset={changeset} />
                      {p.notice.hint ? <p className="notice-hint">{p.notice.hint}</p> : null}
                    </>
                  )}
                  <p className="problem-where">
                    {field ? <span>{field}</span> : null}
                    {p.locale ? <span className="chip">{i18n.languageName(p.locale)}</span> : null}
                    {p.path || p.field ? (
                      <Button size="sm" variant="quiet" onPress={() => onGo(p)}>
                        {t("problems.goTo")}
                      </Button>
                    ) : null}
                  </p>
                </li>
              );
            })}
          </ul>
        ) : null}
      </div>
    </section>
  );
}
