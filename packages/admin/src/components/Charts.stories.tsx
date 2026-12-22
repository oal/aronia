import type { Meta, StoryObj } from "@storybook/react-vite";
import { Bars, LineChart, Spark } from "./Charts.js";

const values = [31, 28, 34, 36, 40, 19, 17, 33, 37, 35, 41, 44, 22, 18, 39, 42, 47, 45, 58, 31, 26, 61, 66, 63, 72, 84, 39, 35];

/**
 * A number per day. The arrow keys, Home and End read it a day at a time, and it is there as a table. One series a
 * chart: people's in violet, AI's in grey, always named in words.
 */
const meta = {
  title: "Components/Charts",
  component: LineChart,
  args: { values, from: "2026-11-03", label: "Views per day, 1,156 in all", unit: (n: number) => (n === 1 ? "1 view" : `${n} views`), column: "Views", tone: "people" },
} satisfies Meta<typeof LineChart>;

export default meta;
type Story = StoryObj<typeof meta>;

export const People: Story = {};
export const Ai: Story = { args: { tone: "ai", label: "Fetches by AI per day, 1,156 in all", height: 128 } };
/** The days it was published are marked. */
export const Published: Story = { args: { published: ["2026-11-10", "2026-11-21"], note: "Counted since 12 March 2026." } };
export const Nothing: Story = { args: { values: values.map(() => 0) } };
export const OneDay: Story = { args: { values: [3] } };

export const InARow: StoryObj<typeof Spark> = {
  render: () => (
    <>
      <Spark values={values} tone="people" />
      <Spark values={values.map(() => 0)} tone="ai" />
    </>
  ),
};

export const AsBars: StoryObj<typeof Bars> = {
  render: () => (
    <Bars
      tone="people"
      label="Where people come from"
      rows={[
        { id: "search", name: "Search engines", value: 1842 },
        { id: "ai", name: "AI assistants", detail: "At least: their apps often don't say", value: 171 },
        { id: "none", name: "Social media", value: 0 },
      ]}
    />
  ),
};
