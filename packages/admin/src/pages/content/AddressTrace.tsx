// Where an address leads (docs/spec/13-admin.md#redirects): redirects.check's answer in words, a step for each address on the
// way with the redirect that sends the visitor on, and how it ends. Where nothing answers it offers a redirect from there, or
// the one that waits to be published. Which redirect applies is the core's answer, never worked out here.
import { Link } from "@tanstack/react-router";
import { useId, type ReactNode } from "react";
import { Icon, type IconName } from "../../components/icons.js";
import { Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { MessageKey, PlainKey } from "../../i18n/types.js";
import { actorName } from "../../model/review.js";
import { redirectsOn, type AddressCheck, type AddressStep, type RedirectItem } from "../../model/redirects.js";

const ENDS = { page: "check", elsewhere: "external", loop: "alert", gone: "alert", nothing: "alert" } as const satisfies { readonly [outcome: string]: IconName };
const HOWS = { manual: "redirects.step.manual", moved: "redirects.step.moved", fallback: "redirects.step.fallback", alias: "redirects.step.alias", letterCase: "redirects.step.letterCase" } as const satisfies { readonly [origin: string]: MessageKey };
const FINAL = { elsewhere: "redirects.end.elsewhere", loop: "redirects.end.loop", gone: "redirects.end.gone", nothing: "redirects.end.nothing" } as const satisfies { readonly [outcome: string]: PlainKey };

/** Whether the address ends at a manual redirect with status 410 (gone): visitors get the not-found page with status 410. */
function isManualGone(check: AddressCheck): boolean {
  const last = check.steps.at(-1);
  return check.outcome === "gone" && last?.redirect?.status === 410 && last.redirect.location === null;
}

/** The answer in a few words. */
export function useVerdict(): (check: AddressCheck) => string {
  const { t } = useI18n();
  return (check) => {
    const sent = redirectsOn(check) > 0;
    switch (check.outcome) {
      case "page":
        return sent ? t("redirects.verdict.leads", { title: check.steps.at(-1)?.page?.title ?? t("entry.untitled") }) : t("redirects.verdict.page");
      case "elsewhere":
        return t("redirects.verdict.elsewhere");
      case "loop":
        return t("redirects.verdict.loop");
      case "gone":
        return t(isManualGone(check) ? (sent ? "redirects.verdict.endsManualGone" : "redirects.verdict.manualGone") : sent ? "redirects.verdict.endsGone" : "redirects.verdict.gone");
      case "nothing":
        return t(sent ? "redirects.verdict.endsNothing" : "redirects.verdict.nothing");
    }
  };
}

export function AddressTrace({
  check,
  changeset,
  onCreate,
  actions,
}: {
  check: AddressCheck;
  /** The layer an entry opens in. */
  changeset: string | null;
  /** Offers a redirect from the address nothing answers at; left out for someone who can't create one. */
  onCreate?: ((step: AddressStep) => void) | undefined;
  /** What can be done with a redirect that waits to be published. */
  actions?: ((redirect: RedirectItem) => ReactNode) | undefined;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const heading = useId();
  const verdict = useVerdict()(check);
  const first = check.steps[0];
  const last = check.steps.at(-1);
  const times = redirectsOn(check);
  const nowhere = check.outcome === "nothing" || (check.outcome === "gone" && !isManualGone(check));
  const waits = check.steps.filter((s) => s.waiting != null);
  return (
    <section className="panel redirect-trace" aria-labelledby={heading} data-testid="address-trace" data-outcome={check.outcome}>
      <h2 id={heading} className="redirect-verdict">
        {verdict}
      </h2>
      <ol className="redirect-steps">
        {check.steps.map((step, i) => (
          <Step key={i} step={step} end={step === last ? check.outcome : null} changeset={changeset} />
        ))}
      </ol>
      {times > 1 && check.outcome === "page" && first?.redirect?.origin === "manual" ? (
        <Notice tone="info" testId="redirect-chain">
          <p>{t("redirects.chain", { count: times, from: first.address, title: last?.page?.title ?? t("entry.untitled") })}</p>
        </Notice>
      ) : null}
      {waits.map((step) => (
        <div key={step.address} className="redirect-fix" data-testid="redirect-waiting">
          <p>
            {step.waiting!.to === null
              ? i18n.rich("redirects.waitingGone", { from: <code>{step.address}</code> })
              : i18n.rich("redirects.waiting", { from: <code>{step.address}</code>, to: <strong>{step.waiting!.to.title ?? step.waiting!.to.url ?? t("entry.untitled")}</strong> })}
          </p>
          <div className="redirect-actions">{actions?.(step.waiting!)}</div>
        </div>
      ))}
      {nowhere && last && last.waiting == null && onCreate ? (
        <div className="redirect-fix">
          <p>{i18n.rich("redirects.offer", { from: <code>{last.address}</code> })}</p>
          <Button variant="primary" icon="plus" onPress={() => onCreate(last)} data-testid="redirect-offer">
            {t("redirects.create")}
          </Button>
        </div>
      ) : null}
    </section>
  );
}

function Step({ step, end, changeset }: { step: AddressStep; end: AddressCheck["outcome"] | null; changeset: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const redirect = step.redirect;
  const facts: string[] = [];
  if (redirect) {
    const how = redirect.origin === "letterCase"
      ? t("redirects.step.letterCase", { status: redirect.status, from: redirect.from })
      : t(HOWS[redirect.origin], { status: redirect.status });
    facts.push(redirect.status === 410 && redirect.location === null ? t("redirects.step.manualGone") : how);
    if (redirect.from.endsWith("/*")) facts.push(t("redirects.step.below", { from: redirect.from.slice(0, -2) || "/" }));
    if (redirect.movedAt && redirect.expiresAt) facts.push(t("redirects.step.kept", { from: i18n.day(redirect.movedAt), until: i18n.day(redirect.expiresAt) }));
    const edit = redirect.entry?.lastEdit;
    if (edit) facts.push(t("redirects.edited", { name: actorName(edit.by, { t }), when: i18n.relative(edit.at) }));
  }
  if (step.page) {
    facts.push(t("redirects.step.page", { title: step.page.title ?? t("entry.untitled") }));
    if (step.page.visibility.length > 0) facts.push(t("redirects.step.restricted"));
  } else if (end !== null && end !== "page") facts.push(t(end === "gone" && redirect?.status === 410 && redirect.location === null ? "redirects.end.manualGone" : FINAL[end]));
  const opens = redirect?.entry?.id ?? step.page?.id;
  return (
    <li data-end={end ?? undefined}>
      <span className="redirect-dot">
        <Icon name={end === null ? "arrowDown" : ENDS[end]} />
      </span>
      <div className="redirect-step">
        <code className="redirect-path">{step.address}</code>
        <p>{facts.join(" ")}</p>
      </div>
      {opens ? (
        <Link to="/entries/$id" params={{ id: opens }} search={{ ...(step.page?.locale && !redirect ? { locale: step.page.locale } : {}), ...(changeset ? { changeset } : {}) }} className="redirect-open" aria-label={t("redirects.openNamed", { title: redirect ? redirect.from : (step.page?.title ?? step.address) })}>
          {t("content.tree.open")}
        </Link>
      ) : null}
    </li>
  );
}
