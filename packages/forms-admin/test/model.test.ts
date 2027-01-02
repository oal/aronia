// The Forms section's model (docs/spec/13-admin.md#forms): received times, deletion warnings, previous and next,
// recipient lines, row summaries and order. Which forms and submissions a person may see is the core's.
import { describe, expect, it, onTestFinished, vi } from "vitest";
import { deletesSoon, neighbourOf, recipientLines, shortTime, summaryOfRow, unhandledFirst } from "../src/model.js";
import { formsText } from "./formsText.js";

/** The admin's short day format, in UTC as counts are kept. */
function day(language: string) {
  return (value: string) => {
    const date = new Date(value);
    const format = { day: "numeric", month: "short", timeZone: "UTC" } as const;
    const short = new Intl.DateTimeFormat(language, format);
    const withYear = new Intl.DateTimeFormat(language, { ...format, year: "numeric" });
    return (date.getUTCFullYear() === new Date().getUTCFullYear() ? short : withYear).format(date);
  };
}

describe("the model", () => {
  it("says a list's received time shortly, and when a submission is soon deleted", () => {
    const now = Date.parse("2026-12-31T12:00:00Z");
    // A day's text has its year outside the clock's own.
    vi.useFakeTimers({ now, toFake: ["Date"] });
    onTestFinished(() => void vi.useRealTimers());
    const enText = formsText("en");
    const nbText = formsText("nb");
    const dayEn = day("en");
    const dayNb = day("nb");
    expect(shortTime("2026-12-31T11:59:40Z", enText, dayEn, now)).toBe("Just now");
    expect(shortTime("2026-12-31T11:55:00Z", enText, dayEn, now)).toBe("5 min ago");
    expect(shortTime("2026-12-31T09:00:00Z", enText, dayEn, now)).toBe("3 h ago");
    expect(shortTime("2026-12-30T15:00:00Z", enText, dayEn, now)).toBe("Yesterday");
    expect(shortTime("2026-12-29T15:00:00Z", enText, dayEn, now)).toBe("Dec 29");
    expect(shortTime("2026-12-30T15:00:00Z", nbText, dayNb, now)).toBe("I går");
    expect(deletesSoon("2027-01-03T12:00:00Z", now)).toBe(true);
    expect(deletesSoon("2027-01-04T12:00:01Z", now)).toBe(false);
    expect(enText("forms.export")).toBe("Export CSV");
    expect(nbText("forms.export")).toBe("Eksporter CSV");
    expect(enText("forms.state.unhandled")).toBe("Unhandled");
    expect(nbText("forms.state.unhandled")).toBe("Ubehandlet");
    expect(nbText("forms.recipients.text")).toBe("Nye innsendinger sendes på e-post til disse adressene.");
    expect(nbText("forms.answer.yes")).toBe("Ja");
  });

  it("finds the previous and next submission by position, even when it is not in the list", () => {
    const rows = [
      { id: "d", receivedAt: "2026-01-04T00:00:00Z" },
      { id: "c", receivedAt: "2026-01-03T00:00:00Z" },
      { id: "b", receivedAt: "2026-01-02T00:00:00Z" },
      { id: "a", receivedAt: "2026-01-01T00:00:00Z" },
    ];
    expect(neighbourOf(rows, rows[1]!, 1)?.id).toBe("b");
    expect(neighbourOf(rows, rows[1]!, -1)?.id).toBe("d");
    expect(neighbourOf(rows, rows[0]!, -1)).toBeNull();
    expect(neighbourOf(rows, rows[3]!, 1)).toBeNull();
    // Not in the list any more: the position between the rows still decides.
    expect(neighbourOf(rows, { id: "c", receivedAt: "2026-01-03T00:00:00Z" }, 1)?.id).toBe("b");
    expect(neighbourOf(rows, { id: "c", receivedAt: "2026-01-03T00:00:00Z" }, -1)?.id).toBe("d");
    expect(neighbourOf(rows, { id: "x", receivedAt: "2026-01-03T12:00:00Z" }, 1)?.id).toBe("c");
    expect(neighbourOf(rows, { id: "x", receivedAt: "2026-01-03T12:00:00Z" }, -1)?.id).toBe("d");
    expect(neighbourOf([], rows[0]!, 1)).toBeNull();
    // Same received time: newest first then id.
    const sameTime = [
      { id: "d", receivedAt: "2026-01-01T00:00:00Z" },
      { id: "b", receivedAt: "2026-01-01T00:00:00Z" },
    ];
    expect(neighbourOf(sameTime, { id: "c", receivedAt: "2026-01-01T00:00:00Z" }, 1)?.id).toBe("b");
    expect(neighbourOf(sameTime, { id: "c", receivedAt: "2026-01-01T00:00:00Z" }, -1)?.id).toBe("d");
    expect(recipientLines(" first@example.com\n\n second@example.com\n")).toEqual([
      { address: "first@example.com", line: 1 },
      { address: "second@example.com", line: 3 },
    ]);
    const en = formsText("en");
    const nb = formsText("nb");
    expect(en("forms.unhandledLabel", { count: 26 })).toBe("unhandled");
    expect(nb("forms.unhandledLabel", { count: 26 })).toBe("ubehandlede");
    expect(nb("forms.unhandledLabel", { count: 1 })).toBe("ubehandlet");
  });

  it("summarises a row from its stored summary and puts forms with something unhandled first", () => {
    expect(summaryOfRow({ summary: [{ label: "Name", text: "Ada" }, { label: "Email", text: "ada@example.com" }, { label: "Message", text: "Hello" }] })).toEqual({
      first: "Ada",
      rest: "ada@example.com · Hello",
    });
    expect(summaryOfRow({ summary: [] })).toEqual({ first: "", rest: "" });
    expect(unhandledFirst([{ unhandled: 0, id: "a" }, { unhandled: 2, id: "b" }, { unhandled: null, id: "c" }]).map((x) => x.id)).toEqual(["b", "a", "c"]);
  });
});
