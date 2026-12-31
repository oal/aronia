// Why an entry can't be taken off the site at a time, or can't stay (docs/spec/13-admin.md#publishing), by the name of what is in the
// way, with links, and what to do. The core says what is in the way; what this doesn't know is shown in the core's words.
import { Link } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { endRefusal, type EndRefused, type InTheWay } from "../../model/endTime.js";
import { typeLabel } from "../../model/form.js";
import { PublishProblems, useEntryReads, useFormModel } from "../../pages/changeset/PublishProblems.js";
import { formatHere } from "../../pages/changeset/zones.js";

/** What the person was doing when it was refused. */
export type EndAct =
  /** Setting an end time. */
  | "set"
  /** Publishing without one. */
  | "without"
  /** Publishing without choosing another than the one it has. */
  | "kept"
  /** The same, for an entry whose end time can't be chosen here. */
  | "other"
  /** Cancelling it. */
  | "cancel";

const HINTS: { readonly [K in InTheWay]: PlainKey } = {
  needs: "end.refused.needs.hint",
  below: "end.refused.below.hint",
  mounted: "end.refused.mounted.hint",
  staysLonger: "end.refused.staysLonger.hint",
  endsSooner: "end.refused.endsSooner.hint",
};

const ACT_HINTS: { readonly [A in Exclude<EndAct, "set">]: PlainKey } = {
  without: "end.refused.without.hint",
  kept: "end.refused.kept.hint",
  other: "end.refused.other.hint",
  cancel: "end.refused.cancel.hint",
};

const TITLES: { readonly [A in EndAct]: PlainKey } = {
  set: "end.refused.title",
  without: "end.refused.without.title",
  kept: "end.refused.kept.title",
  other: "end.refused.other.title",
  cancel: "end.refused.cancel.title",
};

/** How many names a sentence has before it says how many more. */
const NAMED = 5;

/** The entries by the names people know them by: the type's for one without a title, and no name for one the person can't read. */
function useNames(refused: EndRefused, changeset: string | null) {
  const { t } = useI18n();
  const model = useFormModel();
  const reads = useEntryReads(refused.kind === "entries" ? [...refused.blockers.map((b) => b.entry), ...(refused.own ? [refused.own] : [])] : [], changeset);
  const nameOf = (entry: string): string | null => {
    const read = reads.get(entry);
    if (read === null) return null;
    return read === undefined ? t("end.refused.someContent") : (read.title ?? typeLabel(model, read.type));
  };
  return { nameOf };
}

/** What is in the way, in a sentence with links, and what to do. `title`: the entry's whose time it is. */
export function EndReason({ refused, title, changeset = null, act = "set" }: { refused: EndRefused; title: string; changeset?: string | null; act?: EndAct }) {
  const i18n = useI18n();
  const { t, rich } = i18n;
  const { nameOf } = useNames(refused, changeset);
  if (refused.kind === "passed") return <p>{t("end.refused.passed")}</p>;
  if (refused.kind === "breaks") {
    const { id, title: name, publishAt } = refused.changeset;
    const link = (
      <Link to="/changesets/$id" params={{ id }} search={{}} className="text-link">
        {name ?? t("end.refused.someRequest")}
      </Link>
    );
    return (
      <>
        <p>{publishAt === null ? rich("end.refused.breaks", { request: link }) : rich("end.refused.breaks.at", { request: link, when: formatHere(publishAt, i18n.lang) })}</p>
        <p>{t(act === "cancel" ? "end.refused.breaks.cancel.hint" : "end.refused.breaks.hint")}</p>
      </>
    );
  }
  const { blockers } = refused;
  const how = blockers[0]!.how;
  const own = (refused.own && nameOf(refused.own)) ?? title;
  const known = blockers.filter((b) => nameOf(b.entry) !== null);
  const names: ReactNode[] = known.slice(0, NAMED).map((b) => (
    <Link key={b.entry} to="/entries/$id" params={{ id: b.entry }} search={b.locale ? { locale: b.locale } : {}} className="text-link">
      {nameOf(b.entry)}
    </Link>
  ));
  if (known.length > NAMED) names.push(t("end.refused.more", { count: known.length - NAMED }));
  if (known.length < blockers.length) names.push(t("end.refused.hidden"));
  return (
    <>
      <p>{rich(`end.refused.${how}`, { title: own, list: i18n.richList(names) })}</p>
      <p>{t(act === "set" ? HINTS[how] : ACT_HINTS[act])}</p>
    </>
  );
}

/** A refusal as a notice: in these words where it is about an end time, else as any refused publish. */
export function EndRefusal({ error, title, changeset = null, act = "set", children }: { error: unknown; title: string; changeset?: string | null; act?: EndAct; children?: ReactNode }) {
  const refused = endRefusal(error);
  if (refused === null) return <PublishProblems error={error} changeset={changeset} />;
  return (
    <Refused refused={refused} title={title} changeset={changeset} act={act}>
      {children}
    </Refused>
  );
}

function Refused({ refused, title, changeset, act, children }: { refused: EndRefused; title: string; changeset: string | null; act: EndAct; children: ReactNode }) {
  const { t } = useI18n();
  const { nameOf } = useNames(refused, changeset);
  // Cancelled, it would stay longer than the one thing it needs, which says more in a heading than that it can't.
  const longerThan = act === "cancel" && refused.kind === "entries" && refused.blockers.length === 1 ? nameOf(refused.blockers[0]!.entry) : null;
  return (
    <Notice
      tone="warning"
      role="alert"
      title={longerThan !== null ? t("end.refused.cancel.titleThan", { title: longerThan }) : t(refused.kind === "passed" ? "end.refused.passed.title" : TITLES[act])}
      testId="end-refused"
      reason={refused.kind === "entries" ? refused.blockers[0]!.how : refused.kind}
    >
      <EndReason refused={refused} title={title} changeset={changeset} act={act} />
      {children}
    </Notice>
  );
}
