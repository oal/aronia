import { useAdminLanguage } from "@aronia-cms/admin-extensions";
import { useMemo } from "react";
import { DAYS, type DayKey } from "./week";

/** Days and times as the admin's language writes them. */
export function useWords() {
  const language = useAdminLanguage();
  return useMemo(() => {
    const day = new Intl.DateTimeFormat(language, { weekday: "long", timeZone: "UTC" });
    const time = new Intl.DateTimeFormat(language, { hour: language === "en" ? "numeric" : "2-digit", minute: "2-digit", timeZone: "UTC" });
    const list = new Intl.ListFormat(language);
    // 1 January 2024 was a Monday.
    const names = DAYS.map((_, i) => day.format(Date.UTC(2024, 0, 1 + i)));
    return {
      /** As written in a sentence ("mandag"). */
      day: (key: DayKey) => names[DAYS.indexOf(key)]!,
      /** As written alone ("Mandag"). */
      Day: (key: DayKey) => names[DAYS.indexOf(key)]!.replace(/^./u, (first) => first.toLocaleUpperCase(language)),
      time: (value: string) => time.format(new Date(`2024-01-01T${value}Z`)),
      list: (items: readonly string[]) => list.format(items),
    };
  }, [language]);
}
