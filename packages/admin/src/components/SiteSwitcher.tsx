// The site pages work in (docs/spec/13-admin.md#structure), in the sidebar under the mark: "All sites" (for someone who
// reads more than one site) and the sites the host serves, named by their label in the UI language (else their origin's
// host, else their id), each with its mark (its favicon, else its letters; All sites a neutral one), the choice kept per
// tab. Hidden when the host serves one site.
import { Button as AriaButton, Label, ListBox, ListBoxItem, Popover, Select, SelectValue } from "react-aria-components";
import { useSite } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { siteLabel } from "../model/site.js";
import { Icon } from "./icons.js";
import { AllSitesMark, SiteMark } from "./SiteMark.js";

/** The option that stands for every site (no site id is this). */
const ALL = "*";

export function SiteSwitcher({ className }: { className?: string | undefined }) {
  const { t, lang } = useI18n();
  const { sites, site, allSites, mayChooseAll, setSite } = useSite();
  if (sites.length <= 1 || site === null) return null;
  const options = [
    ...(mayChooseAll ? [{ id: ALL, label: t("shell.allSites"), site: null }] : []),
    ...sites.map((s) => ({ id: s.id, label: siteLabel(s, lang), site: s })),
  ];
  const markOf = (option: (typeof options)[number]) => (option.site ? <SiteMark site={option.site} label={option.label} /> : <AllSitesMark />);
  const current = options.find((o) => o.id === (allSites ? ALL : site));
  return (
    <Select
      className={`site-switcher${className ? ` ${className}` : ""}`}
      value={allSites ? ALL : site}
      onChange={(key) => {
        if (key === ALL) return setSite(null);
        const found = options.find((o) => o.id === key);
        if (found) setSite(found.id);
      }}
      data-testid="site-switcher"
    >
      {/* The label shows over the button, outside it: the button's own text is the site, so its name ("Example Site")
          holds all of its visible text (WCAG 2.5.3, Label in Name). */}
      <Label className="site-switcher-label">{t("shell.site")}</Label>
      {/* The chosen site's mark shows over the button's start, outside it as the label is: the button's text is the
          site's name alone. */}
      {current ? <span className="site-switcher-mark">{markOf(current)}</span> : null}
      <AriaButton className="site-switcher-button">
        <span className="site-switcher-text">
          <SelectValue className="site-switcher-value">{({ selectedText }) => selectedText}</SelectValue>
        </span>
        <Icon name="chevronDown" className="site-switcher-chevron" />
      </AriaButton>
      <Popover className="popover site-switcher-popover" placement="bottom start" offset={6}>
        <ListBox className="listbox" items={options}>
          {(option) => (
            <ListBoxItem id={option.id} className="listbox-item" textValue={option.label}>
              {({ isSelected }) => (
                <>
                  <span className="site-option">
                    {markOf(option)}
                    <span>{option.label}</span>
                  </span>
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
