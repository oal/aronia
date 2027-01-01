import { SectionLink, useMessages, type SectionProps } from "@aronia-cms/admin-extensions";
import { messages } from "./messages";
import styles from "./Section.module.css";

/** A small two-page section for the sample: an overview and the weekdays, linked to each other. */
export function OpeningHoursSection({ path, search }: SectionProps) {
  const page = path[0] ?? "";
  if (page === "weekdays") return <Weekdays search={search} />;
  if (page !== "") return <Unknown />;
  return <Overview search={search} />;
}

function Overview({ search }: { search: Readonly<Record<string, string>> }) {
  const t = useMessages(messages);
  return (
    <section className={styles.section} data-testid="opening-hours-section">
      <header className={styles.head}>
        <h1>{t("sectionTitle")}</h1>
        <p className={styles.lede}>{t("sectionLede")}</p>
      </header>
      <div className={styles.card}>
        <SectionLink path={["weekdays"]} className={styles.link} data-testid="opening-hours-weekdays-link">
          {t("weekdaysLink")}
        </SectionLink>
      </div>
      {search["day"] === undefined ? null : (
        <p className={styles.note} data-testid="opening-hours-day">
          {search["day"]}
        </p>
      )}
    </section>
  );
}

function Weekdays({ search }: { search: Readonly<Record<string, string>> }) {
  const t = useMessages(messages);
  return (
    <section className={styles.section} data-testid="opening-hours-weekdays">
      <header className={styles.head}>
        <h1>{t("weekdaysTitle")}</h1>
        <p className={styles.lede}>{t("weekdaysText")}</p>
      </header>
      {search["day"] === undefined ? null : (
        <p className={styles.note} data-testid="opening-hours-day">
          {search["day"]}
        </p>
      )}
      <div className={styles.card}>
        <SectionLink path={[]} className={styles.link} data-testid="opening-hours-back-link">
          {t("backLink")}
        </SectionLink>
      </div>
    </section>
  );
}

function Unknown() {
  const t = useMessages(messages);
  return (
    <section className={styles.section} data-testid="opening-hours-unknown">
      <header className={styles.head}>
        <h1>{t("unknownTitle")}</h1>
        <p className={styles.lede}>{t("unknownText")}</p>
      </header>
      <div className={styles.card}>
        <SectionLink path={[]} className={styles.link} data-testid="opening-hours-back-link">
          {t("backLink")}
        </SectionLink>
      </div>
    </section>
  );
}
