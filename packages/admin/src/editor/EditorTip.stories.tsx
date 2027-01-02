import type { Meta, StoryObj } from "@storybook/react-vite";
import { EditorTip } from "./EditorTip.js";

/** A line on the bar that explains one of its buttons the first time it matters. In the editor that button has the arrow and the ring. */
const meta = {
  title: "Editor/Tip",
  component: EditorTip,
  args: { tip: "edit", title: "Change this page", text: "Choose Edit, then click the text you want to change.", onClose: () => undefined },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof EditorTip>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Edit: Story = {};

export const Publish: Story = { args: { tip: "publish", title: "Saved, but not live yet", text: "Visitors see your changes when you publish them." } };

/** In a request it has the request's colour. */
export const Request: Story = {
  args: { tip: "request", title: "You are working in Spring opening hours", text: "A request collects edits to several pages, so they can be approved and published together. Switch to Draft to leave it." },
};

export const LongNorwegian: Story = {
  args: {
    tip: "request",
    title: "Du jobber i Nye åpningstider for hovedbiblioteket og alle filialene gjennom sommeren",
    text: "En forespørsel samler endringer på flere sider, så de kan godkjennes og publiseres sammen. Bytt til Utkast for å gå ut av den.",
  },
};
