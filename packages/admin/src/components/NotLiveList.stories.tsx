import type { Meta, StoryObj } from "@storybook/react-vite";
import { useMemo } from "react";
import { ids, manifest } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useI18n } from "../i18n/i18n.js";
import { readForm } from "../model/form.js";
import type { NotLive } from "../model/notLive.js";
import { NotLiveNotice, WithoutTextNotice } from "./NotLiveList.js";

const pictures = ["Seed trays on a bench", "Garden shed.jpg", "The old oak", "Volunteers in May", "Map of the garden", "Greenhouse", "Pond"];

function List({ count, more, withoutText }: { count: number; more: boolean; withoutText: boolean }) {
  const Shown = withoutText ? WithoutTextNotice : NotLiveNotice;
  const { lang } = useI18n();
  const model = useMemo(() => readForm(manifest as Parameters<typeof readForm>[0], lang), [lang]);
  const items = pictures.slice(0, count).map((_, i): NotLive => ({ entry: ids.gardenTalk, target: `0195f3b0-0000-7000-8000-0000000001a${i}`, pointer: i === 1 ? "" : "/fields/summary", locales: ["en"] }));
  return (
    <StoryRouter path="/content">
      <Shown items={items} more={more} named={(entry) => (entry === ids.gardenTalk ? { title: "Garden talk in April", type: "eventPage" } : { title: pictures[Number(entry.at(-1))]!, type: "image" })} model={model} changeset={null} />
    </StoryRouter>
  );
}

/** References that lead nowhere once something is published, by the names of the entries and the field. */
const meta = {
  title: "Components/Not live",
  component: List,
  args: { count: 2, more: false, withoutText: false },
} satisfies Meta<typeof List>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Some: Story = {};

/** Five are named, and the rest counted. */
export const Many: Story = { args: { count: 7 } };

/** The core left some out. */
export const MoreThanTheCoreNames: Story = { args: { count: 7, more: true } };

/** Pictures nobody has described: a reminder that stops nothing. */
export const PicturesWithoutADescription: Story = { args: { withoutText: true } };
