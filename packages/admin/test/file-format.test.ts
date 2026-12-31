// How a file's format reads in the lists and the fields: as people name it, never as a media type.
import { describe, expect, it } from "vitest";
import { fileFormat } from "../src/model/assets.js";

describe("a file's format", () => {
  it.each([
    ["image/jpeg", "pier.jpg", "JPEG"],
    ["image/png", null, "PNG"],
    ["image/svg+xml", null, "SVG"],
    ["application/pdf", "report.pdf", "PDF"],
    ["video/mp4", null, "MP4"],
    ["audio/mpeg", null, "MP3"],
    ["text/plain", "notes.txt", "TXT"],
    ["application/vnd.openxmlformats-officedocument.wordprocessingml.document", "terms.docx", "Word"],
    ["application/octet-stream", "plan.dwg", "DWG"],
    ["application/octet-stream", null, null],
    [null, "scan.tiff", "TIFF"],
  ])("%s, %s: %s", (mediaType, name, format) => {
    expect(fileFormat(mediaType, name)).toBe(format);
  });
});
