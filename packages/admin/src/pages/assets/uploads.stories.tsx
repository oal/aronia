import type { Meta, StoryObj } from "@storybook/react-vite";
import { assetIds } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { UploadList, type UploadItem } from "./uploads.js";

const items: UploadItem[] = [
  { key: "1", name: "courtyard-oak.jpg", size: 3_481_600, loaded: 3_481_600, state: "done", problem: null, entry: { id: assetIds.courtyard, type: "image", title: null } },
  { key: "2", name: "spring-programme-final-version-for-print.pdf", size: 1_204_224, loaded: 530_000, state: "uploading", problem: null, entry: null },
  { key: "3", name: "reading-room-panorama.tif", size: 96_468_992, loaded: 0, state: "refused", problem: { message: "The file is larger than the 50 MB this site takes.", hint: "Save it smaller, or as a JPEG." }, entry: null },
  { key: "5", name: "opening-hours.pdf", size: 81_000, loaded: 81_000, state: "refused", problem: { message: "This kind of file can't be used here. These can: images and video.", hint: "Choose another file." }, entry: null },
  { key: "4", name: "childrens-corner.png", size: 812_000, loaded: 0, state: "waiting", problem: null, entry: null },
];

const askingItems: UploadItem[] = items.slice(0, 2).map((i) => ({ ...i, state: "asking", loaded: i.size, entry: null, sites: ["main", "docs"] }));

function Uploads({ state }: { state: "busy" | "done" | "asking" }) {
  const shown = state === "busy" ? items : state === "asking" ? askingItems : items.map((i) => (i.state === "uploading" || i.state === "waiting" ? { ...i, state: "cancelled" as const } : i));
  return (
    <StoryRouter path="/assets">
      <UploadList items={shown} busy={state !== "done"} onClear={() => undefined} onCancel={() => undefined} onAnswer={() => undefined} />
    </StoryRouter>
  );
}

/**
 * The upload queue: each file's name and size, its progress while it uploads, then the asset made for it, or the
 * core's reason for refusing it. Cancel per file and Cancel all while files wait or upload.
 */
const meta = {
  title: "Assets/Uploads",
  component: Uploads,
  args: { state: "busy" },
} satisfies Meta<typeof Uploads>;

export default meta;
type Story = StoryObj<typeof meta>;

/** One done, one uploading, one refused, one waiting. */
export const InProgress: Story = {};

/** Finished: the ones still waiting were cancelled. */
export const Finished: Story = { args: { state: "done" } };

/** Files of an asset type limited to several sites wait for the person to say which site. */
export const WaitingForASite: Story = { args: { state: "asking" } };
