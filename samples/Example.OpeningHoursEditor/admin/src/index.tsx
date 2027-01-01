import { defineExtension } from "@aronia-cms/admin-extensions";
import { WeekEditor } from "./WeekEditor";

export default defineExtension({
  editors: { week: { component: WeekEditor, labelling: "group" } },
});
