import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { DrawerTab } from "../model/drawer.js";
import { DRAWER_TABS, DrawerHead } from "./EditorDrawer.js";
import { tabIds } from "./preview/layout.js";

const labels = { fields: "Fields", problems: "Problems", details: "Details", history: "History" } as const;

function Drawer({ shown }: { shown: readonly DrawerTab[] }) {
  const [tab, setTab] = useState(shown[0]!);
  return (
    <aside className="editor-drawer" aria-label="Fields, problems and details">
      <DrawerHead title="Garden talk in April" typeName="Event" tabs={shown.map((id) => ({ id, label: labels[id], ...(id === "problems" ? { count: "2" } : {}) }))} tab={tab} onTab={setTab} onClose={() => undefined} />
      {shown.map((id) => (
        <div key={id} className="editor-drawer-panel" role="tabpanel" id={tabIds(DRAWER_TABS, id).panel} aria-labelledby={tabIds(DRAWER_TABS, id).tab} hidden={id !== tab}>
          <p>{labels[id]}</p>
        </div>
      ))}
    </aside>
  );
}

/** The drawer's head: the entry's name and type, Close, and its tabs. */
const meta = { title: "Editor/Drawer", component: Drawer, args: { shown: ["fields", "problems", "details", "history"] } } satisfies Meta<typeof Drawer>;

export default meta;
type Story = StoryObj<typeof meta>;

export const BesideAPage: Story = {};

/** While the form has the stage: the rest of the entry. */
export const BesideTheForm: Story = { args: { shown: ["problems", "details", "history"] } };
