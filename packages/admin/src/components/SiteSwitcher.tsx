// The site pages work in (docs/spec/13-admin.md#structure), in the sidebar under the mark: the sites the host serves,
// named by their origin's host (else their id), the choice kept per tab. Hidden when the host serves one site.
import { Button as AriaButton, Label, ListBox, ListBoxItem, Popover, Select, SelectValue } from "react-aria-components";
import { useSite } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { siteLabel } from "../model/site.js";
import { Icon } from "./icons.js";

export function SiteSwitcher({ className }: { className?: string | undefined }) {
  const { t } = useI18n();
  const { sites, site, setSite } = useSite();
  if (sites.length <= 1 || site === null) return null;
  const options = sites.map((s) => ({ id: s.id, label: siteLabel(s) }));
  return (
    <Select
      className={`site-switcher${className ? ` ${className}` : ""}`}
      value={site}
      onChange={(key) => {
        const found = options.find((o) => o.id === key);
        if (found) setSite(found.id);
      }}
    >
      <Label className="visually-hidden">{t("shell.site")}</Label>
      <AriaButton className="site-switcher-button">
        <span className="site-switcher-text">
          <span className="site-switcher-label" aria-hidden="true">
            {t("shell.site")}
          </span>
          <SelectValue className="site-switcher-value" />
        </span>
        <Icon name="chevronDown" className="site-switcher-chevron" />
      </AriaButton>
      <Popover className="popover site-switcher-popover" placement="bottom start" offset={6}>
        <ListBox className="listbox" items={options}>
          {(option) => (
            <ListBoxItem id={option.id} className="listbox-item" textValue={option.label}>
              {({ isSelected }) => (
                <>
                  <span>{option.label}</span>
                  {isSelected ? <Icon name="check" className="listbox-check" /> : null}
                </>
              )}
            </ListBoxItem>
          )}
        </ListBox>
      </Popover>
    </Select>
  );
}
