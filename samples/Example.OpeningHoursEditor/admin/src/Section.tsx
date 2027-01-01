import { SectionLink, useMessages, type SectionProps } from "@aronia-cms/admin-extensions";
import { messages } from "./messages";
import { DAYS, hoursOf, isOpen, usualWeek } from "./week";
import { useWords } from "./words";
import styles from "./Section.module.css";

/** The section at /admin/opening-hours. One component draws all its pages: `path` and `search` are the rest of the address. */
export function OpeningHoursSection({ path, search }: SectionProps) {
  if (path.length === 0) return <Overview />;
  if (path.length === 1 && path[0] === "week") return <UsualWeek openOnly={search["open"] === "true"} />;
  return <PageNotFound />;
}

// Every page starts with one h1: the admin moves the focus to it when the page shows, and styles it.
function Overview() {
  const t = useMessages(messages);
  return (
    <div className={styles.page}>
      <h1>{t("sectionTitle")}</h1>
      <p className={styles.text}>{t("sectionText")}</p>
      <p>
        <SectionLink path={["week"]} className={styles.link}>
          {t("weekLink")}
        </SectionLink>
      </p>
    </div>
  );
}

/** The hours "Add opening hours" starts with. `?open=true` shows the open days only, so the choice can be linked to. */
function UsualWeek({ openOnly }: { openOnly: boolean }) {
  const t = useMessages(messages);
  const words = useWords();
  const week = usualWeek();
  const days = DAYS.filter((day) => !openOnly || isOpen(hoursOf(week, day)));
  return (
    <div className={styles.page}>
      <h1>{t("weekTitle")}</h1>
      <p className={styles.text}>{t("weekText")}</p>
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
        <BackLink />
      </p>
    </div>
  );
}

/** An address the section doesn't have, such as an old link. */
function PageNotFound() {
  const t = useMessages(messages);
  return (
    <div className={styles.page}>
      <h1>{t("notFoundTitle")}</h1>
      <p className={styles.text}>{t("notFoundText")}</p>
      <p>
        <BackLink />
      </p>
    </div>
  );
}

function BackLink() {
  const t = useMessages(messages);
  return (
    <SectionLink path={[]} className={styles.link}>
      {t("back")}
    </SectionLink>
  );
}
