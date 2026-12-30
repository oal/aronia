// Why an entry can't be taken off the site at a time (docs/spec/13-admin.md#publishing), by the name of what is in the way, with
// links, and what to do. The core says what is in the way; what this doesn't know is shown in the core's words.
import { Link } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { endRefusal, type EndRefused, type InTheWay } from "../../model/endTime.js";
import { PublishProblems, useEntryTitles } from "../../pages/changeset/PublishProblems.js";

const HINTS: { readonly [K in InTheWay]: PlainKey } = {
  needs: "end.refused.needs.hint",
  below: "end.refused.below.hint",
  mounted: "end.refused.mounted.hint",
  staysLonger: "end.refused.staysLonger.hint",
  endsSooner: "end.refused.endsSooner.hint",
};

/** How many names a sentence has before it says how many more. */
const NAMED = 5;

/** What is in the way, in a sentence with links, and what to do. `title`: the entry's whose time it is. */
export function EndReason({ refused, title, changeset = null }: { refused: EndRefused; title: string; changeset?: string | null }) {
  const i18n = useI18n();
  const { t, rich } = i18n;
  const titles = useEntryTitles(refused.kind === "entries" ? [...refused.blockers.map((b) => b.entry), ...(refused.own ? [refused.own] : [])] : [], changeset);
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
        <p>{publishAt === null ? rich("end.refused.breaks", { request: link }) : rich("end.refused.breaks.at", { request: link, when: i18n.dateTime(publishAt) })}</p>
        <p>{t("end.refused.breaks.hint")}</p>
      </>
    );
  }
  const { blockers } = refused;
  const how = blockers[0]!.how;
  const own = (refused.own && titles.get(refused.own)?.title) ?? title;
  const names: ReactNode[] = blockers.slice(0, NAMED).map((b) => (
    <Link key={b.entry} to="/entries/$id" params={{ id: b.entry }} search={b.locale ? { locale: b.locale } : {}} className="text-link">
      {titles.get(b.entry)?.title ?? t("entry.untitled")}
    </Link>
  ));
  const list = i18n.richList(blockers.length > NAMED ? [...names, t("end.refused.more", { count: blockers.length - NAMED })] : names);
  return (
    <>
      <p>{rich(`end.refused.${how}`, { title: own, list })}</p>
      <p>{t(HINTS[how])}</p>
    </>
  );
}

/** A refusal as a notice: in these words where it is about an end time, else as any refused publish. */
export function EndRefusal({ error, title, changeset = null, children }: { error: unknown; title: string; changeset?: string | null; children?: ReactNode }) {
  const { t } = useI18n();
  const refused = endRefusal(error);
  if (refused === null) return <PublishProblems error={error} changeset={changeset} />;
  return (
    <Notice tone="warning" role="alert" title={t(refused.kind === "passed" ? "end.refused.passed.title" : "end.refused.title")} testId="end-refused" reason={refused.kind === "entries" ? refused.blockers[0]!.how : refused.kind}>
      <EndReason refused={refused} title={title} changeset={changeset} />
      {children}
    </Notice>
  );
}
