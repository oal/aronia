import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect } from "react";
import { assetHost } from "../../testing/fixtures.js";
import { MediaPlayer, type MediaFile } from "./MediaPlayer.js";

const files: { [name: string]: MediaFile } = {
  video: { sha256: "a6".repeat(32), mediaType: "video/webm", name: "reading-room-tour.webm" },
  audio: { sha256: "a7".repeat(32), mediaType: "audio/wav", name: "interview.wav" },
  unsupported: { sha256: "a8".repeat(32), mediaType: "video/x-msvideo", name: "archive-clip.avi" },
};

function State({ file, label, state }: { file: MediaFile; label?: string | undefined; state: "video" | "audio" | "unsupported" | "noPicture" | "failed" }) {
  // A browser's own error is what the states are about: answer its range probe like a file it can't play, or a failure.
  useEffect(() => {
    if (state !== "unsupported" && state !== "failed") return;
    const original = globalThis.fetch;
    globalThis.fetch = async (input, init) => {
      if (String(input).startsWith("data:") || (String(input).includes("/uploads/") && String(input).includes("/content"))) {
        if (state === "unsupported") return new Response(null, { status: 206 });
        return new Response(
          JSON.stringify({ type: "about:blank", title: "Something went wrong", status: 500, code: "internal", reason: null, detail: "The file couldn't be read.", hint: "Try again later.", fix: null, errors: [] }),
          { status: 500, headers: { "content-type": "application/problem+json" } },
        );
      }
      return original(input, init);
    };
    return () => {
      globalThis.fetch = original;
    };
  }, [state]);

  useEffect(() => {
    if (state === "video" || state === "audio") return;
    let observer: MutationObserver | null = null;
    const trigger = () => {
      const element = document.querySelector<HTMLMediaElement>('[data-testid^="media-player-"]');
      if (element === null) return false;
      if (state === "noPicture") {
        Object.defineProperty(element, "videoWidth", { configurable: true, get: () => 0 });
        element.dispatchEvent(new Event("loadedmetadata"));
      } else {
        element.dispatchEvent(new Event("error"));
      }
      return true;
    };
    if (!trigger()) {
      observer = new MutationObserver(() => {
        if (trigger()) observer?.disconnect();
      });
      observer.observe(document.body, { childList: true, subtree: true });
    }
    return () => observer?.disconnect();
  }, [state]);
  return <MediaPlayer file={file} label={label} />;
}

/**
 * An uploaded video or audio file in the asset editor: the browser's own controls, nothing starting by itself. A file the
 * browser can't play says so and offers the download; a video with no picture keeps its player with a note and the
 * download; a failed range check says what went wrong with Try again.
 */
const meta = {
  title: "Assets/Media player",
  component: State,
  args: { file: files.video!, label: "Reading room tour", state: "video" },
  parameters: { fakeHost: assetHost() },
} satisfies Meta<typeof State>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Video: Story = {};
export const Audio: Story = { args: { file: files.audio!, label: "Interview at the kitchen table", state: "audio" } };
/** A format the browser can't play: the message and the download. */
export const Unsupported: Story = { args: { file: files.unsupported!, label: "Archive clip", state: "unsupported" } };
/** A video with sound only, or a codec the browser can't show: the player stays, with a note and the download. */
export const NoPicture: Story = { args: { label: "Sound-only clip", state: "noPicture" } };
/** The range probe failed: the problem, with Try again. */
export const Failed: Story = { args: { label: "Reading room tour", state: "failed" } };
