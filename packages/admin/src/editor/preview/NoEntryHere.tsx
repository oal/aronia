import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";

/** In the bar's place for the save state, while the page on the stage is an address without an entry. */
export function NoEntryHere() {
  const { t } = useI18n();
  return (
    <span className="bar-state" data-testid="preview-no-entry" title={t("preview.nowhere.title")}>
      <Icon name="link" />
      <span>{t("preview.nowhere")}</span>
    </span>
  );
}
