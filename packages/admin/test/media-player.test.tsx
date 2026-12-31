// The asset media player against the fake host: video and audio elements with controls and no autoplay, a fresh
// signed link for playback and downloads, an expired link renewed once at the same place, an unsupported file with a
// download, a video with no picture, and a failed probe with Try again. The player holds no rules: it asks uploads.link
// and shows what the host answers.
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MediaPlayer, type MediaFile } from "../src/components/MediaPlayer.js";
import { assetHost, fixtureWav } from "../testing/fixtures.js";
import { demoHost } from "../demo/host.js";
import { libraryWorld } from "../demo/scenes.js";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type Call, type Json } from "../testing/fakeHost.js";

const BASE = "/api/authoring/v1";
const SHA = "aa".repeat(32);
const VIDEO: MediaFile = { sha256: SHA, mediaType: "video/webm", name: "reading-room.webm" };
const AUDIO: MediaFile = { sha256: SHA, mediaType: "audio/wav", name: "interview.wav" };

interface LinkAnswer {
  status: number;
  body: Json;
  headers?: { [name: string]: string };
}

function mediaHost(link: (n: number) => LinkAnswer = (n) => ({ status: 200, body: { url: `${BASE}/uploads/${SHA}/content?access=${n}~ok`, expiresAt: "2027-03-01T11:00:00Z" } })) {
  let links = 0;
  const host = fakeHost(async (call: Call) => {
    if (call.path.split("?")[0] !== `${BASE}/uploads/${SHA}/link`) return undefined;
    links++;
    return link(links);
  });
  return { host, links: () => links };
}

function show(file: MediaFile = VIDEO, label?: string, link?: (n: number) => LinkAnswer) {
  const { host, links } = mediaHost(link);
  render(
    <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
      <MediaPlayer file={file} label={label} />
    </FakeAdmin>,
  );
  return { host, links };
}

function problemError(detail: string, hint: string): Response {
  return new Response(
    JSON.stringify({ type: "about:blank", title: "Something went wrong", status: 500, code: "internal", reason: null, detail, hint, fix: null, errors: [] }),
    { status: 500, headers: { "content-type": "application/problem+json" } },
  );
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  sessionStorage.clear();
  localStorage.clear();
});

describe("the media player", () => {
  it("shows a video and an audio element with controls and never starts by itself", async () => {
    const first = show(VIDEO, "Reading room tour");
    const video = (await screen.findByTestId("media-player-video")) as HTMLVideoElement;
    expect(video.tagName).toBe("VIDEO");
    expect(video.controls).toBe(true);
    expect(video.autoplay).toBe(false);
    expect(video.loop).toBe(false);
    expect(video.getAttribute("preload")).toBe("metadata");
    expect(video.hasAttribute("playsinline")).toBe(true);
    expect(video.getAttribute("aria-label")).toBe("Reading room tour");
    expect(video.getAttribute("src")).toBe(`${BASE}/uploads/${SHA}/content?access=1~ok`);
    expect(first.links()).toBe(1);
    expect(first.host.calls.filter((c) => c.path.startsWith(`${BASE}/uploads/${SHA}/link`))).toHaveLength(1);
    cleanup();

    // Without a title the file's name is its label.
    const second = show(AUDIO);
    const audio = (await screen.findByTestId("media-player-audio")) as HTMLAudioElement;
    expect(audio.tagName).toBe("AUDIO");
    expect(audio.controls).toBe(true);
    expect(audio.autoplay).toBe(false);
    expect(audio.loop).toBe(false);
    expect(audio.getAttribute("preload")).toBe("metadata");
    expect(audio.getAttribute("aria-label")).toBe("interview.wav");
    expect(audio.getAttribute("src")).toBe(`${BASE}/uploads/${SHA}/content?access=1~ok`);
    expect(second.links()).toBe(1);
  });

  it("says when the browser can't play a file and downloads it with a fresh link", async () => {
    const fetchSpy = vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(null, { status: 206 }));
    let clicked: { href: string | null; download: string | null } | null = null;
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      clicked = { href: this.getAttribute("href"), download: this.getAttribute("download") };
    });
    const { links } = show(VIDEO, "Reading room tour");
    const video = await screen.findByTestId("media-player-video");
    fireEvent.error(video);

    expect(await screen.findByText("This browser can't play this file. Download it to check it.")).toBeTruthy();
    expect(screen.queryByTestId("media-player-video")).toBeNull();
    expect(fetchSpy).toHaveBeenCalledTimes(1);
    const [url, init] = fetchSpy.mock.calls[0]!;
    expect(url).toBe(`${BASE}/uploads/${SHA}/content?access=1~ok`);
    expect(new Headers(init?.headers).get("range")).toBe("bytes=0-0");

    fireEvent.click(screen.getByRole("button", { name: "Download" }));
    await waitFor(() => expect(clicked).not.toBeNull());
    expect(links()).toBe(2);
    expect(clicked).toEqual({ href: `${BASE}/uploads/${SHA}/content?access=2~ok`, download: "reading-room.webm" });
  });

  it("renews an expired link once, restores the position and resumes a playing file", async () => {
    const fetchSpy = vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(null, { status: 403 }));
    const { links } = show(VIDEO);
    const video = (await screen.findByTestId("media-player-video")) as HTMLVideoElement;
    video.currentTime = 42;
    Object.defineProperty(video, "paused", { configurable: true, get: () => false });
    const play = vi.fn(() => Promise.resolve());
    Object.defineProperty(video, "play", { configurable: true, value: play });

    fireEvent.error(video);
    await waitFor(() => expect(video.getAttribute("src")).toBe(`${BASE}/uploads/${SHA}/content?access=2~ok`));
    await waitFor(() => expect(video.currentTime).toBe(42));
    await waitFor(() => expect(play).toHaveBeenCalledTimes(1));
    expect(links()).toBe(2);
    expect(fetchSpy).toHaveBeenCalledTimes(1);
  });

  it("renews an expired link once for a paused file without starting playback", async () => {
    const fetchSpy = vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(null, { status: 403 }));
    const { links } = show(VIDEO);
    const video = (await screen.findByTestId("media-player-video")) as HTMLVideoElement;
    video.currentTime = 17;
    const play = vi.fn(() => Promise.resolve());
    Object.defineProperty(video, "play", { configurable: true, value: play });

    fireEvent.error(video);
    await waitFor(() => expect(video.getAttribute("src")).toBe(`${BASE}/uploads/${SHA}/content?access=2~ok`));
    await waitFor(() => expect(video.currentTime).toBe(17));
    await new Promise((resolve) => setTimeout(resolve, 10));
    expect(play).not.toHaveBeenCalled();
    expect(links()).toBe(2);
    expect(fetchSpy).toHaveBeenCalledTimes(1);
  });

  it("adds a note and the download to a video with no picture, keeping the player", async () => {
    show(VIDEO, "Reading room tour");
    const video = (await screen.findByTestId("media-player-video")) as HTMLVideoElement;
    Object.defineProperty(video, "videoWidth", { configurable: true, get: () => 0 });
    fireEvent.loadedMetadata(video);
    expect(await screen.findByText("No picture to show. The file has only sound, or this browser can't show its video.")).toBeTruthy();
    expect(screen.getByTestId("media-player-video")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Download" })).toBeTruthy();

    // A picture that does load takes the note away.
    Object.defineProperty(video, "videoWidth", { configurable: true, get: () => 640 });
    fireEvent.loadedMetadata(video);
    await waitFor(() => expect(screen.queryByText("No picture to show. The file has only sound, or this browser can't show its video.")).toBeNull());
  });

  it("shows the problem with Try again when the probe fails", async () => {
    const fetchSpy = vi.spyOn(globalThis, "fetch").mockImplementation(async () => problemError("The file couldn't be read.", "Try again later."));
    const { links } = show(VIDEO, "Reading room tour");
    const video = await screen.findByTestId("media-player-video");
    fireEvent.error(video);

    expect(await screen.findByText("The file couldn't be read.")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    await waitFor(() => expect(links()).toBe(2));
    expect(await screen.findByTestId("media-player-video")).toBeTruthy();
    expect(fetchSpy).toHaveBeenCalledTimes(1);
  });

  it("stops when a renewed link is refused again and shows the problem", async () => {
    const fetchSpy = vi.spyOn(globalThis, "fetch").mockImplementation(async () =>
      new Response(
        JSON.stringify({ type: "about:blank", title: "Refused", status: 403, code: "refused", reason: "signatureRequired", detail: "The signed link isn't valid.", hint: "Ask for a new link.", fix: null, errors: [] }),
        { status: 403, headers: { "content-type": "application/problem+json" } },
      ),
    );
    const { links } = show(VIDEO);
    const video = await screen.findByTestId("media-player-video");
    fireEvent.error(video);
    await waitFor(() => expect(video.getAttribute("src")).toBe(`${BASE}/uploads/${SHA}/content?access=2~ok`));
    fireEvent.error(video);

    expect(await screen.findByText("The signed link isn't valid.")).toBeTruthy();
    expect(links()).toBe(2);
    expect(fetchSpy).toHaveBeenCalledTimes(2);
  });

  it("pauses when the player leaves view", async () => {
    let notify: ((entries: { isIntersecting: boolean }[]) => void) | null = null;
    vi.stubGlobal(
      "IntersectionObserver",
      class {
        constructor(callback: (entries: { isIntersecting: boolean }[]) => void) {
          notify = callback;
        }
        observe() {}
        disconnect() {}
      },
    );
    show(VIDEO);
    const video = (await screen.findByTestId("media-player-video")) as HTMLVideoElement;
    const pause = vi.fn();
    Object.defineProperty(video, "pause", { configurable: true, value: pause });
    act(() => notify!([{ isIntersecting: false }]));
    expect(pause).toHaveBeenCalledTimes(1);
    act(() => notify!([{ isIntersecting: true }]));
    expect(pause).toHaveBeenCalledTimes(1);
  });

  it("sets an empty download attribute when the blob has no stored name", async () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(null, { status: 206 }));
    let clicked: { href: string | null; hasDownload: boolean; download: string | null } | null = null;
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      clicked = { href: this.getAttribute("href"), hasDownload: this.hasAttribute("download"), download: this.getAttribute("download") };
    });
    show({ sha256: SHA, mediaType: "video/webm", name: null });
    const video = await screen.findByTestId("media-player-video");
    fireEvent.error(video);
    await screen.findByText("This browser can't play this file. Download it to check it.");
    fireEvent.click(screen.getByRole("button", { name: "Download" }));

    await waitFor(() => expect(clicked).not.toBeNull());
    expect(clicked).toEqual({ href: `${BASE}/uploads/${SHA}/content?access=2~ok`, hasDownload: true, download: "" });
  });
});

describe("the media fixtures", () => {
  const WEBM_SHA = "a6".repeat(32);
  const WAV_SHA = "a7".repeat(32);

  it.each([
    ["assetHost", assetHost()],
    ["libraryWorld", libraryWorld()],
  ])("%s serves ranged WebM video and WAV audio at the signed content address", async (_, handler) => {
    const host = fakeHost(handler);
    const videoLink = (await (await host.fetch(`${BASE}/uploads/${WEBM_SHA}/link`)).json()) as { url: string };
    expect(videoLink.url.startsWith("data:video/webm;base64,")).toBe(true);
    const audioLink = (await (await host.fetch(`${BASE}/uploads/${WAV_SHA}/link`)).json()) as { url: string };
    expect(audioLink.url.startsWith("data:audio/wav;base64,")).toBe(true);
    const video = await host.fetch(`${BASE}/uploads/${WEBM_SHA}/content?access=4102444800~fixture`, { headers: { Range: "bytes=0-3" } });
    expect(video.status).toBe(206);
    expect(video.headers.get("content-type")).toBe("video/webm");
    expect(video.headers.get("accept-ranges")).toBe("bytes");
    expect(video.headers.get("content-range")).toMatch(/^bytes 0-3\/\d+$/);
    expect([...(new Uint8Array(await video.arrayBuffer()))]).toEqual([0x1a, 0x45, 0xdf, 0xa3]);

    const full = await host.fetch(`${BASE}/uploads/${WAV_SHA}/content?access=4102444800~fixture`);
    expect(full.status).toBe(200);
    expect(full.headers.get("content-type")).toBe("audio/wav");
    expect(full.headers.get("accept-ranges")).toBe("bytes");
    const wav = new Uint8Array(await full.arrayBuffer());
    expect(String.fromCharCode(...wav.slice(0, 4))).toBe("RIFF");
    expect(String.fromCharCode(...wav.slice(8, 12))).toBe("WAVE");

    const part = await host.fetch(`${BASE}/uploads/${WAV_SHA}/content?access=4102444800~fixture`, { headers: { Range: "bytes=44-47" } });
    expect(part.status).toBe(206);
    expect(part.headers.get("content-range")).toBe(`bytes 44-47/${wav.length}`);
    expect(new Uint8Array(await part.arrayBuffer())).toEqual(wav.slice(44, 48));

    const past = await host.fetch(`${BASE}/uploads/${WAV_SHA}/content?access=4102444800~fixture`, { headers: { Range: `bytes=${wav.length}-` } });
    expect(past.status).toBe(416);
    expect(past.headers.get("content-range")).toBe(`bytes */${wav.length}`);
  });

  it("demoHost serves uploaded audio through its link with ranges", async () => {
    const host = fakeHost(demoHost().handler);
    const form = new FormData();
    const bytes = fixtureWav();
    const fileBytes = new Uint8Array(bytes.length);
    fileBytes.set(bytes);
    form.append("file", new File([fileBytes.buffer], "demo-notes.wav", { type: "audio/wav" }));
    const uploaded = await host.fetch(`${BASE}/uploads`, { method: "POST", body: form });
    expect(uploaded.status).toBe(201);
    const sha = ((await uploaded.json()) as { blob: { sha256: string } }).blob.sha256;
    const linked = await host.fetch(`${BASE}/uploads/${sha}/link`);
    expect(linked.status).toBe(200);
    const { url } = (await linked.json()) as { url: string };
    expect(url.startsWith("data:audio/wav;base64,")).toBe(true);
    const data = Uint8Array.from(atob(url.slice(url.indexOf(",") + 1)), (c) => c.charCodeAt(0));
    expect(String.fromCharCode(...data.slice(0, 4))).toBe("RIFF");
    const content = await host.fetch(`${BASE}/uploads/${sha}/content`, { headers: { Range: "bytes=0-3" } });
    expect(content.status).toBe(206);
    expect(content.headers.get("content-type")).toBe("audio/wav");
    expect(content.headers.get("content-range")).toMatch(new RegExp(`^bytes 0-3/\\d+$`));
    expect(String.fromCharCode(...new Uint8Array(await content.arrayBuffer()))).toBe("RIFF");
  });
});
