import type { Meta, StoryObj } from "@storybook/react-vite";
import { assetHost } from "../../testing/fixtures.js";
import { AssetThumb, type ThumbFile } from "./assets.js";

const files: { [name: string]: ThumbFile | null } = {
  image: { sha256: "a1".repeat(32), mediaType: "image/jpeg", name: "apple-trees.jpg", focalPoint: { x: 0.35, y: 0.45 } },
  pdf: { sha256: "a5".repeat(32), mediaType: "application/pdf", name: "spring-programme.pdf" },
  video: { sha256: "a6".repeat(32), mediaType: "video/mp4", name: "reading-room-tour.mp4" },
  missing: null,
};

function Thumbs({ file }: { file: keyof typeof files }) {
  return (
    <div className="story-thumbs">
      <AssetThumb file={files[file] ?? null} alt={file === "image" ? "Apple trees in bloom" : ""} width={384} />
    </div>
  );
}

/**
 * An asset's thumbnail: an image read through the Authoring API (so drafts' files show), cropped around its focal
 * point; any other file as its kind's icon and its extension.
 */
const meta = {
  title: "Assets/Thumbnail",
  component: Thumbs,
  args: { file: "image" },
  argTypes: { file: { control: "select", options: Object.keys(files) } },
  parameters: { fakeHost: assetHost() },
} satisfies Meta<typeof Thumbs>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Image: Story = {};
export const Pdf: Story = { args: { file: "pdf" } };
export const Video: Story = { args: { file: "video" } };
export const NoFile: Story = { args: { file: "missing" } };
