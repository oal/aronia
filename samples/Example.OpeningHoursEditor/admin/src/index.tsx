import { defineExtension } from "@aronia-cms/admin-extensions";
import { OpeningHoursSection } from "./Section";
import { WeekEditor } from "./WeekEditor";

export default defineExtension({
  editors: { week: { component: WeekEditor, labelling: "group" } },
  section: { component: OpeningHoursSection },
});
