// Covers: runtime.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import type { ReactNode } from "react";
import type { AdminExtensionConfig } from "../../config.js";
import { DocumentPage } from "../../components/DocumentPage.js";
import { Frame } from "../../components/Shell.js";
import { libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { SectionNameContext } from "./context.js";
import { EntryLink, SectionLink } from "./runtime.js";
import { useI18n } from "../../i18n/i18n.js";
import { SectionFailure, SectionPage, type SectionFailureKind } from "./SectionHost.js";
import { SectionLoading } from "./SectionLoading.js";

const TITLES: Readonly<Record<string, string>> = { en: "Opening hours", nb: "Åpningstider", da: "Åbningstider", sv: "Öppettider", de: "Öffnungszeiten", fr: "Horaires d'ouverture" };
const LONG = { en: "Opening hours and seasonal closures for every branch", nb: "Åpningstider og sesongstengte dager for alle avdelinger", de: "Öffnungszeiten und saisonale Schließtage aller Zweigstellen" };

/** A section whose script never comes. */
function section(name: string, titles: Readonly<Record<string, string>>, icon: string): AdminExtensionConfig {
  return { name, api: 1, base: "data:text/javascript,", script: `await new Promise(() => {}) // ${name}`, styles: [], editors: [], section: { titles, icon, operations: ["entries.find"] } };
}

const HOURS = section("opening-hours", TITLES, "clock");

const useTitle = () => TITLES[useI18n().lang] ?? "Opening hours";

function Waiting() {
  return <SectionLoading title={useTitle()} />;
}

function Failed({ kind, start = null }: { kind: SectionFailureKind; start?: string | null }) {
  return <SectionFailure title={useTitle()} kind={kind} start={start} />;
}

function InFrame({ path = "/opening-hours", children }: { path?: string; children: ReactNode }) {
  return (
    <StoryRouter path={path}>
      <Frame>{children}</Frame>
    </StoryRouter>
  );
}

/** What the admin draws in place of an extension's section: while its script loads, and when it can't be shown. */
const meta = {
  title: "Extensions/Section",
  component: InFrame,
  args: { children: null },
  parameters: { layout: "fullscreen", fakeHost: libraryHost(), extensions: [HOURS] },
} satisfies Meta<typeof InFrame>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The title at once, with the focus; the sign that it loads after 400 ms. */
export const Loading: Story = { args: { children: <Waiting /> } };

/** The script didn't come. */
export const NotLoaded: Story = { args: { children: <Failed kind="load" /> } };

/** The section threw on one of its pages: a reload may bring it back, and its first page may still work. */
export const StoppedWorking: Story = { args: { path: "/opening-hours/week", children: <Failed kind="render" start="opening-hours" /> } };

/** Built for another version of the extension API: a reload changes nothing. */
export const OtherVersion: Story = { args: { children: <Failed kind="version" /> } };

/** The host declares a section that the script doesn't have. */
export const WithoutSection: Story = { args: { children: <Failed kind="missing" /> } };

/** A long title, in the panel, the bar and the page, beside another extension's. */
export const LongTitle: Story = {
  args: { path: "/branches", children: <SectionPage name="branches" splat="" search={{}} /> },
  parameters: { extensions: [section("branches", LONG, "clock"), HOURS] },
};

/** A section's own page, with a link to another of its pages and one to an entry. */
export const OwnPage: Story = {
  args: {
    children: (
      <SectionNameContext.Provider value="opening-hours">
        <DocumentPage title="Opening hours" lede="When each branch is open.">
          <p>
            <SectionLink path={["week"]} className="text-link">
              The usual week
            </SectionLink>
          </p>
          <p>
            <EntryLink id="e1" className="text-link">
              Edit the main branch
            </EntryLink>
          </p>
        </DocumentPage>
      </SectionNameContext.Provider>
    ),
  },
};
