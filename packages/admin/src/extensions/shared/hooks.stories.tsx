// Stories for the extension API's hooks: the person, actor names, formats, messages with plurals, and the tab's
// chosen site, layer and change count.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { changesets, libraryHost } from "../../../testing/fixtures.js";
import { useChangeCount } from "../../components/refresh.js";
import { SectionNameContext } from "../sections/context.js";
import { useChosenSite, useRefreshAdmin, useWorkingIn } from "../sections/choices.js";
import { useMessages } from "../runtime.js";
import { useActorName, useFormats, useMe } from "./hooks.js";

const messages = {
  en: {
    title: "Messages",
    items: { one: "{count} submission", other: "{count} submissions" },
  },
  nb: {
    title: "Meldinger",
    items: { one: "{count} innsending", other: "{count} innsendinger" },
  },
};

function Show() {
  const me = useMe();
  const name = useActorName();
  const formats = useFormats();
  const t = useMessages(messages);
  const now = Date.parse("2026-12-09T14:33:00Z");
  return (
    <div className="story-pad story-stack">
      <h2 className="section-title">{t("title")}</h2>
      <dl className="story-labels">
        <dt>Person</dt>
        <dd data-testid="hook-me">{me === null ? "…" : `${name(me)} (${me.id}, ${me.client ?? "no client"})`}</dd>
        <dt>Actor name</dt>
        <dd>{name({ id: "local-developer", kind: "user" })} · {name({ id: "system", kind: "system" })}</dd>
        <dt>Date and time</dt>
        <dd>{formats.dateTime("2026-12-09T14:30:00Z")}</dd>
        <dt>Relative time</dt>
        <dd>{formats.relative("2026-12-09T14:30:00Z", now)}</dd>
        <dt>Day</dt>
        <dd>{formats.day("2026-12-09T00:00:00Z")}</dd>
        <dt>Number</dt>
        <dd>{formats.number(1234.5)}</dd>
        <dt>Language</dt>
        <dd>{formats.languageName("nb")}</dd>
        <dt>Plurals</dt>
        <dd data-testid="hook-plurals">{[0, 1, 2, 1234].map((count) => t("items", { count })).join(" · ")}</dd>
      </dl>
    </div>
  );
}

function InASectionHooks() {
  const chosen = useChosenSite();
  const working = useWorkingIn();
  const count = useChangeCount();
  const refresh = useRefreshAdmin();
  const [layer, setLayer] = useState<string | null>(null);
  return (
    <div className="story-pad story-stack">
      <h2 className="section-title">In a section</h2>
      <dl className="story-labels">
        <dt>Ready</dt>
        <dd data-testid="hook-ready">{chosen.ready ? "yes" : "…"}</dd>
        <dt>Sites</dt>
        <dd data-testid="hook-sites">{chosen.sites.length === 0 ? "none" : chosen.sites.map((site) => `${site.label} (${site.id})`).join(" · ")}</dd>
        <dt>Chosen site</dt>
        <dd data-testid="hook-site">{chosen.ready ? (chosen.allSites ? "All sites" : (chosen.site ?? "none")) : "…"}</dd>
        <dt>Changeset</dt>
        <dd data-testid="hook-changeset">{working.changeset ?? "Shared draft"}</dd>
        <dt>Layer for a new entry</dt>
        <dd data-testid="hook-layer">{working.layerShown(null) ?? "Shared draft"}</dd>
        <dt>Change count</dt>
        <dd data-testid="hook-count">{count}</dd>
      </dl>
      <div className="buttons">
        {chosen.sites.map((site) => (
          <button key={site.id} type="button" onClick={() => chosen.choose(site.id)}>
            Choose {site.label}
          </button>
        ))}
        <button type="button" onClick={() => void working.layerFor(null).then((next) => setLayer(next ?? "Shared draft"))}>
          Ask for the layer
        </button>
        <button type="button" onClick={() => refresh(working.changeset)}>
          Refresh the admin
        </button>
      </div>
      <p data-testid="hook-layer-asked">{layer === null ? "" : `Layer for a new entry: ${layer}`}</p>
    </div>
  );
}

function InASectionShow() {
  return (
    <SectionNameContext.Provider value="opening-hours">
      <InASectionHooks />
    </SectionNameContext.Provider>
  );
}

const meta = {
  title: "Extensions/Hooks",
  component: Show,
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof Show>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The person, actor names, formats and plural messages. */
export const HooksStory: Story = {};

/** The sites, the chosen site, the layer and the change count, as a section reads them. */
export const InASection: Story = {
  render: () => <InASectionShow />,
  parameters: { fakeHost: libraryHost({ twoSites: true }), site: "events", workingIn: changesets.april },
};
