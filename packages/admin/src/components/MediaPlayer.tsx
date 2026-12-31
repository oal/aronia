// An asset's video or audio file, played with the browser's own controls (docs/spec/13-admin.md#assets). The page's
// CSP allows media only from its own origin, and a media element can't send a bearer token, so the file is loaded from
// the signed, short-lived address uploads.link gives. Nothing starts by itself; seeking goes through the content
// endpoint's range requests.
import { useQuery } from "@tanstack/react-query";
import { AroniaError, toProblem } from "@aronia-cms/client";
import { useEffect, useRef, useState, type SyntheticEvent } from "react";
import { describeProblem, type ProblemView } from "../api.js";
import { useApp } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { ProblemNotice } from "./Problem.js";
import { Button } from "./ui.js";

/** The file a media player plays: what uploads.link names. */
export interface MediaFile {
  sha256: string;
  mediaType: string | null;
  name: string | null;
}

/** A failed response from the content address as the API's error shape, so describeProblem can say what it means. */
async function problemFrom(response: Response): Promise<AroniaError> {
  const text = await response.text();
  let body: unknown = null;
  if (text.length > 0) {
    try {
      body = JSON.parse(text);
    } catch {
      body = null;
    }
  }
  return new AroniaError(toProblem(response.status, body));
}

/**
 * Plays an uploaded video or audio file, with controls and no autoplay. A file the browser can't play says so and offers
 * the download; one with no picture (sound-only, or a codec the browser can't show) keeps its controls and adds a note
 * and the download. An expired signed link is renewed once, at the place playback was, and resumes only if it was
 * playing. The player pauses when its container leaves view or is hidden.
 */
export function MediaPlayer({ file, label }: { file: MediaFile; label?: string | null | undefined }) {
  const { api } = useApp();
  const i18n = useI18n();
  const { t } = i18n;
  const kind = file.mediaType?.toLowerCase().startsWith("audio/") ? "audio" : "video";
  const title = label?.trim() || file.name?.trim() || file.sha256;
  const link = useQuery({
    queryKey: ["upload-link", file.sha256],
    queryFn: () => api.call("uploads.link", { sha256: file.sha256 }),
    // A changed src restarts playback, so the address is read once and not again behind the person's back.
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    retry: false,
  });
  const [mode, setMode] = useState<"player" | "unsupported" | "failed">("player");
  const [problem, setProblem] = useState<ProblemView | null>(null);
  const [noPicture, setNoPicture] = useState(false);
  const [downloading, setDownloading] = useState(false);
  const [downloadProblem, setDownloadProblem] = useState<ProblemView | null>(null);
  const rootRef = useRef<HTMLDivElement>(null);
  const mediaRef = useRef<HTMLMediaElement | null>(null);
  const renewedRef = useRef(false);
  const probingRef = useRef(false);
  const restoreRef = useRef<{ time: number; play: boolean } | null>(null);

  // Another file in the same place starts fresh.
  useEffect(() => {
    setMode("player");
    setProblem(null);
    setNoPicture(false);
    setDownloadProblem(null);
    renewedRef.current = false;
    probingRef.current = false;
    restoreRef.current = null;
  }, [file.sha256]);

  const src = link.data?.url ?? null;

  /** After a renewed link loads, put playback back where it was, and resume only if it was playing. */
  const applyRestore = () => {
    const pending = restoreRef.current;
    const media = mediaRef.current;
    if (pending === null || media === null) return;
    try {
      media.currentTime = pending.time;
      restoreRef.current = null;
    } catch {
      // The browser has no metadata yet: its own loadedmetadata handler applies it.
      return;
    }
    if (pending.play) void media.play().catch(() => undefined);
  };

  useEffect(() => {
    if (src !== null) applyRestore();
    // applyRestore reads the refs and writes the media element; only a new src is a reason to run it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [src]);

  // `.editor-file` is hidden, not unmounted, behind another page or an earlier version: pause when it stops being shown.
  useEffect(() => {
    const root = rootRef.current;
    if (!root || typeof IntersectionObserver === "undefined") return;
    const observer = new IntersectionObserver((entries) => {
      if (entries.some((entry) => !entry.isIntersecting)) {
        mediaRef.current?.pause();
      }
    });
    observer.observe(root);
    return () => observer.disconnect();
  }, [file.sha256]);

  const fail = (error: unknown) => {
    setProblem(describeProblem(error, i18n));
    setMode("failed");
  };

  const onMediaError = async () => {
    if (probingRef.current) return;
    const media = mediaRef.current;
    const url = src;
    if (media === null || url === null) return;
    probingRef.current = true;
    const at = media.currentTime;
    const wasPlaying = !media.paused;
    try {
      // The probe asks for one byte with a range: 206 or 200 says the file is fine and the browser is what can't play it;
      // 403 says the signed address expired.
      const response = await fetch(url, { headers: { Range: "bytes=0-0" }, credentials: "same-origin" });
      if (response.status === 403) {
        if (renewedRef.current) {
          fail(await problemFrom(response));
          return;
        }
        renewedRef.current = true;
        restoreRef.current = { time: at, play: wasPlaying };
        const next = await link.refetch();
        if (next.isError) {
          fail(next.error);
          return;
        }
        if (next.data?.url === url) {
          media.load();
          applyRestore();
        }
        return;
      }
      if (response.status === 200 || response.status === 206) {
        setNoPicture(false);
        setMode("unsupported");
        return;
      }
      fail(await problemFrom(response));
    } catch (error) {
      fail(error);
    } finally {
      probingRef.current = false;
    }
  };

  const onLoadedMetadata = (event: SyntheticEvent<HTMLMediaElement>) => {
    applyRestore();
    if (kind === "video") {
      const video = event.currentTarget as HTMLVideoElement;
      setNoPicture(video.videoWidth === 0);
    }
  };

  const retry = async () => {
    renewedRef.current = false;
    restoreRef.current = null;
    setProblem(null);
    setMode("player");
    const result = await link.refetch();
    if (result.data?.url === src) mediaRef.current?.load();
  };

  const download = async () => {
    setDownloading(true);
    setDownloadProblem(null);
    try {
      // A fresh address for the download, not the one the player may have outlived.
      const fresh = await api.call("uploads.link", { sha256: file.sha256 });
      const anchor = document.createElement("a");
      anchor.href = fresh.url;
      if (file.name) anchor.download = file.name;
      anchor.rel = "noopener";
      document.body.appendChild(anchor);
      anchor.click();
      anchor.remove();
    } catch (error) {
      setDownloadProblem(describeProblem(error, i18n));
    } finally {
      setDownloading(false);
    }
  };

  const media =
    kind === "audio" ? (
      <audio
        key={file.sha256}
        ref={(element) => {
          mediaRef.current = element;
        }}
        controls
        preload="metadata"
        src={src ?? undefined}
        aria-label={title}
        onError={() => void onMediaError()}
        onLoadedMetadata={onLoadedMetadata}
        data-testid="media-player-audio"
      />
    ) : (
      <video
        key={file.sha256}
        ref={(element) => {
          mediaRef.current = element;
        }}
        controls
        playsInline
        preload="metadata"
        src={src ?? undefined}
        aria-label={title}
        onError={() => void onMediaError()}
        onLoadedMetadata={onLoadedMetadata}
        data-testid="media-player-video"
      />
    );

  const downloadButton = (
    <Button size="sm" isPending={downloading} onPress={() => void download()}>
      {t("editor.media.download")}
    </Button>
  );

  const downloadFailure =
    downloadProblem === null ? null : (
      <p className="field-local-error" role="alert">
        {downloadProblem.message}
        {downloadProblem.hint ? ` ${downloadProblem.hint}` : ""}
      </p>
    );

  let content;
  if (link.isPending) {
    content = (
      <p className="loading" role="status">
        <span className="spinner" aria-hidden="true" />
        {t("common.loading")}
      </p>
    );
  } else if (link.isError) {
    content = (
      <>
        <ProblemNotice error={link.error} />
        <div className="media-player-actions">
          <Button size="sm" onPress={() => void retry()}>
            {t("common.retry")}
          </Button>
        </div>
      </>
    );
  } else if (mode === "failed") {
    content = (
      <>
        {problem === null ? null : <ProblemNotice problem={problem} />}
        <div className="media-player-actions">
          <Button size="sm" onPress={() => void retry()}>
            {t("common.retry")}
          </Button>
        </div>
      </>
    );
  } else if (mode === "unsupported") {
    content = (
      <>
        <p className="media-player-note" role="status">
          {t("editor.media.unsupported")}
        </p>
        <div className="media-player-actions">{downloadButton}</div>
        {downloadFailure}
      </>
    );
  } else {
    content = (
      <>
        {media}
        {noPicture ? (
          <>
            <p className="media-player-note" role="status">
              {t("editor.media.noPicture")}
            </p>
            <div className="media-player-actions">{downloadButton}</div>
          </>
        ) : null}
        {downloadFailure}
      </>
    );
  }

  return (
    <div ref={rootRef} className="media-player" data-testid="media-player" data-kind={kind} data-state={mode}>
      {content}
    </div>
  );
}
