// Stories for the extension API's hooks: the person, actor names, formats and messages with plurals.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { libraryHost } from "../../../testing/fixtures.js";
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

const meta = {
  title: "Extensions/Hooks",
  component: Show,
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof Show>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The person, actor names, formats and plural messages. */
export const HooksStory: Story = {};
