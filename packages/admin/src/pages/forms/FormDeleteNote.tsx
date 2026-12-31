// What deleting a form says about its submissions (docs/spec/13-admin.md#forms): how many there are, from forms.list,
// and that they stay readable in the Forms section until their time is out. A form's submissions outlive the form.
import { showsForms, useAccess } from "../../app.js";
import { Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { useFormsList } from "./queries.js";

export function FormDeleteNote({ entry }: { entry: string }) {
  const { t } = useI18n();
  const shown = showsForms(useAccess().data);
  const list = useFormsList(shown);
  const item = list.data?.items.find((one) => one.id === entry) ?? null;
  if (item === null || item.submissions === null || item.spam === null) return null;
  const total = item.submissions + item.spam;
  if (total === 0) return null;
  return (
    <Notice tone="warning" testId="form-delete-submissions">
      <p>{t("forms.deleteForm.count", { count: total })}</p>
      {item.spam > 0 ? <p>{t("forms.deleteForm.spam", { count: item.spam })}</p> : null}
      <p>{t("forms.deleteForm.stay")}</p>
    </Notice>
  );
}
