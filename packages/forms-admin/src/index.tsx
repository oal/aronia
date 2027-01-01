// The Forms admin extension (docs/spec/13-admin.md#forms): Aronia.Forms declares its section and serves this build.
// The entry names the one component that draws every Forms page.
import { defineExtension } from "@aronia-cms/admin-extensions";
import { FormsSection } from "./FormsSection.js";

export { FormsSection };
export { DeleteSubmissionDialog } from "./DeleteSubmissionDialog.js";
export { SubmissionDetail } from "./SubmissionDetail.js";

export default defineExtension({
  section: { component: FormsSection },
});
