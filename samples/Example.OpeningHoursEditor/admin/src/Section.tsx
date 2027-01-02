import { DocumentPage, SectionLink, SectionTabs, useFormats, useMessages, type SectionProps } from "@aronia-cms/admin-extensions";
import { messages } from "./messages";
import { DAYS, hoursOf, isOpen, usualWeek, type DayKey } from "./week";
import { useWords } from "./words";
import styles from "./Section.module.css";

/** The section at /admin/opening-hours. One component draws all its pages: `path` and `search` are the rest of the address. */
export function OpeningHoursSection({ path, search }: SectionProps) {
  if (path.length === 0) return <Overview />;
  if (path.length === 1 && path[0] === "week") return <UsualWeek openOnly={search["open"] === "true"} />;
  return <PageNotFound />;
}

/** The usual week is Monday to Sunday; 1 January 2024 was a Monday. */
function todayKey(): DayKey {
  return DAYS[(new Date().getUTCDay() + 6) % 7] ?? "monday";
}

function SectionTabsBar() {
  const t = useMessages(messages);
  return (
    <SectionTabs
      label={t("sectionTitle")}
      tabs={[
        { label: t("sectionTitle"), path: [] },
        { label: t("weekTitle"), path: ["week"] },
      ]}
    />
  );
}

function Overview() {
  const t = useMessages(messages);
  const formats = useFormats();
  const words = useWords();
  const hours = hoursOf(usualWeek(), todayKey());
  return (
    <DocumentPage title={t("sectionTitle")} description={t("sectionText")}>
      <SectionTabsBar />
      <p className={styles.text}>
        {formats.day(new Date())}: {hours.opens === null || hours.closes === null ? t("closed") : `${words.time(hours.opens)} ${t("to")} ${words.time(hours.closes)}`}
      </p>
    </DocumentPage>
  );
}

/** The hours "Add opening hours" starts with. `?open=true` shows the open days only, so the choice can be linked to. */
function UsualWeek({ openOnly }: { openOnly: boolean }) {
  const t = useMessages(messages);
  const words = useWords();
  const week = usualWeek();
  const days = DAYS.filter((day) => !openOnly || isOpen(hoursOf(week, day)));
  return (
    <DocumentPage title={t("weekTitle")} description={t("weekText")}>
      <SectionTabsBar />
      <dl className={styles.week}>
        {days.map((day) => {
          const { opens, closes } = hoursOf(week, day);
          return (
            <div key={day} className={styles.day}>
              <dt>{words.Day(day)}</dt>
              <dd>{opens === null || closes === null ? t("closed") : `${words.time(opens)} ${t("to")} ${words.time(closes)}`}</dd>
            </div>
          );
        })}
      </dl>
      <p className={styles.links}>
        <SectionLink path={["week"]} search={openOnly ? {} : { open: "true" }} className={styles.link}>
          {t(openOnly ? "allDays" : "openDays")}
        </SectionLink>
      </p>
    </DocumentPage>
  );
}

/** An address the section doesn't have, such as an old link. */
function PageNotFound() {
  const t = useMessages(messages);
  return (
    <DocumentPage title={t("notFoundTitle")} description={t("notFoundText")}>
      <SectionTabsBar />
    </DocumentPage>
  );
}
