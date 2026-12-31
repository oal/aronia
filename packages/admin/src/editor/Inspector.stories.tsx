import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { ago, ids, inHours, people } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useI18n } from "../i18n/i18n.js";
import type { Check, FoundProblem } from "./check.js";
import { EntryPanel } from "./EntryPanel.js";
import { ProblemsPanel } from "./ProblemsPanel.js";
import type { Lease } from "./lease.js";
import { TabBar, tabIds, type TabItem } from "./preview/layout.js";

const scratch: Scratch = {
  fields: [
    { key: "title", kind: "text", label: "Title", required: true, localized: true },
    { key: "summary", kind: "text", label: "Summary", multiLine: true, nullable: true, localized: true },
    { key: "place", kind: "text", label: "Place", nullable: true, localized: true },
  ],
  values: { title: "Garden talk in April", summary: "Bring your questions about spring planting.", place: null },
  localized: true,
};

const problems: FoundProblem[] = [
  { error: { pointer: "/fields/summary", code: "maxLength", message: "Summary is longer than 300 characters.", entry: "", locale: "en" }, path: "summary", field: "summary", locale: "en", label: null, was: undefined },
  { error: { pointer: "/fields/place", code: "requiredMissing", message: "Place is required to publish.", entry: "", locale: "nb" }, path: null, field: "place", locale: "nb", label: null, was: undefined },
];

const entryProblem: FoundProblem = {
  notice: { code: "routeTaken", title: "The entry can't be published", message: "Another page has this entry's URL.", hint: "Change the slug, then check again." },
  path: null,
  field: null,
  locale: null,
};

type Tab = "fields" | "problems" | "details";

interface Props {
  tab: Tab;
  check: "idle" | "running" | "none" | "found" | "entry" | "notLive" | "rechecking" | "recheckFailed";
  others?: boolean;
  /** It comes off the site at a time: it will, or couldn't. */
  ends?: "later" | "failed";
  /** The person may change that. */
  mayEnd?: boolean;
}

const claude: Lease = { locale: "en", layer: null, actor: { kind: "user", id: people.kari.id, client: "Claude" }, name: people.kari.name, since: ago(3), expiresAt: inHours(0.1) } as Lease;

function Inspector({ tab: initial, check: state, others = false, ends, mayEnd = true }: Props) {
  const i18n = useI18n();
  const { t } = i18n;
  const [tab, setTab] = useState<Tab>(initial);
  const found = state === "found" ? problems : state === "entry" ? [entryProblem] : [];
  const check: Check = state === "idle" ? { state: "idle" } : state === "running" ? { state: "running" } : { state: "done", problems: found, notLive: state === "notLive" ? [{ entry: ids.gardenTalk, target: ids.volunteer, pointer: "/fields/place", locales: ["en"] }] : [], other: null, ...(state === "rechecking" ? { recheck: "running" as const } : state === "recheckFailed" ? { recheck: "failed" as const } : {}) };
  const tabs: readonly TabItem<Tab>[] = [
    { id: "fields", label: t("editor.tab.fields"), icon: "pencil" },
    { id: "problems", label: t("problems.title"), icon: "alert", count: found.length > 0 ? i18n.number(found.length) : null },
    { id: "details", label: t("editor.details"), icon: "info" },
  ];
  const panel = (id: Tab) => ({ id: tabIds("story-inspector", id).panel, role: "tabpanel", "aria-labelledby": tabIds("story-inspector", id).tab, hidden: tab !== id });
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ session, model, type, target }) => (
          <aside className="editor-inspector story-inspector">
            <TabBar label={t("editor.inspector")} prefix="story-inspector" tabs={tabs} selected={tab} onSelect={setTab} className="inspector-tabs" />
            <div className="inspector-panel" {...panel("fields")}>
              <p className="muted">{t("editor.tab.fields")}</p>
            </div>
            <div className="inspector-panel" {...panel("problems")}>
              <ProblemsPanel check={check} model={model} type={type} onGo={() => setTab("fields")} onCheck={() => undefined} />
            </div>
            <div className="inspector-panel" {...panel("details")}>
              <EntryPanel
                entry={ends === undefined ? session.sys : { ...session.sys, publishUntilEntry: "2027-05-01T16:00:00Z", ...(ends === "later" ? { publishUntilLocale: "2027-04-25T16:00:00Z", publishUntilChanged: true } : { publishUntilFailed: { title: "The entry is still used", detail: "Spring opening hours needs this entry." } }) }}
                target={target}
                statuses={[
                  { locale: "en", status: "changed" },
                  { locale: "nb", status: "published" },
                ]}
                others={others ? [claude] : []}
                ends={ends === undefined ? [] : [...(ends === "later" ? [{ locale: "en", at: "2027-04-25T16:00:00Z" }] : []), { locale: null, at: "2027-05-01T16:00:00Z" }]}
                failures={ends === undefined || ends === "later" ? [] : [{ locale: null, at: "2027-05-01T16:00:00Z", problem: { title: "The entry is still used" } }]}
                onEnd={mayEnd ? () => undefined : null}
              />
            </div>
          </aside>
        )}
      </ScratchForm>
    </StoryRouter>
  );
}

/**
 * The editor's inspector (the form's column): Fields, Problems with the count the last check found, and Details, as
 * WAI-ARIA tabs (arrow keys, Home and End) whose panels stay mounted while hidden.
 */
const meta = {
  title: "Editor/Inspector",
  component: Inspector,
  args: { tab: "problems", check: "found" },
  parameters: { layout: "padded", fakeHost: formHost(scratch) },
} satisfies Meta<typeof Inspector>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A problem's field was changed: the core is asked again. */
export const ProblemsRechecking: Story = { args: { check: "rechecking" } };

/** That check got no answer. */
export const ProblemsRecheckFailed: Story = { args: { check: "recheckFailed" } };

/** The problems panel after a check: each problem, its field and locale, Go to field. */
export const ProblemsFound: Story = {};

/** Before any check: what Check for problems does. */
export const ProblemsIdle: Story = { args: { check: "idle" } };

/** A check running. */
export const ProblemsRunning: Story = { args: { check: "running" } };

/** Nothing to fix. */
export const NoProblems: Story = { args: { check: "none" } };

/** Nothing stops it, but something it refers to won't be on the site. */
export const RefersToWhatIsntLive: Story = { args: { check: "notLive" } };

/** A problem about the entry as a whole that names no field: its own reason and wording, with no field link. */
export const EntryWideProblem: Story = { args: { check: "entry" } };

/** Details: the variants, who has it open, the last edit, when it was published, its address. */
export const Details: Story = { args: { tab: "details", check: "idle", others: true } };

/** It comes off the site at a time, sooner in English than as a whole, as this changeset has it. */
export const EndTime: Story = { args: { tab: "details", check: "idle", ends: "later" } };

/** Somebody who may not change it is only told. */
export const EndTimeRead: Story = { args: { tab: "details", check: "idle", ends: "later", mayEnd: false } };

/** Its time came and it couldn't be taken down, so it is still published. */
export const EndTimeRefused: Story = { args: { tab: "details", check: "idle", ends: "failed" } };
