// What the page says of a failure in its own words, in both languages (api.ts).
import { describe, expect, it } from "vitest";
import { AroniaError, toProblem } from "@aronia-cms/client";
import { describeProblem, errorText, isUnanswered } from "../src/api.js";
import { createI18n } from "../src/i18n/i18n.js";
import { problem } from "../testing/fakeHost.js";

const [en, nb] = [createI18n("en"), createI18n("nb")];
const refusal = (extra: Parameters<typeof problem>[5]) => new AroniaError(toProblem(422, problem(422, "validation", "breaksScheduled", "The changeset 'Summer' (0195f3b0), scheduled for 2026-06-01 08:00 UTC, would fail.", "Unschedule that changeset.", { errors: [], ...extra }).body));

describe("a call that got no answer", () => {
  it.each(["Failed to fetch", "NetworkError when attempting to fetch resource.", "network error", "Load failed", "The network connection was lost.", "The Internet connection appears to be offline."])("is told in the reader's language: %s", (message) => {
    expect(describeProblem(new TypeError(message), en)).toMatchObject({ title: "No connection", message: "The CMS didn't answer. Check your connection, and try again." });
    expect(describeProblem(new TypeError(message), nb)).toMatchObject({ title: "Ingen forbindelse", message: "CMS-et svarte ikke. Sjekk nettforbindelsen, og prøv igjen." });
  });

  it("isn't taken for a fault in the page, or a page that couldn't be loaded", () => {
    for (const message of ["x is undefined", "Failed to fetch dynamically imported module: https://cms.example.com/a.js"]) expect(isUnanswered(new TypeError(message))).toBe(false);
    expect(isUnanswered(new Error("Failed to fetch"))).toBe(false);
  });
});

describe("a change that would break a scheduled request", () => {
  it("names the request and its time, without ids or UTC times", () => {
    const error = refusal({ changeset: { id: "0195f3b0", title: "Summer", publishAt: "2026-06-01T08:00:00Z" } });
    const said = describeProblem(error, nb);
    expect(said.title).toBe("En planlagt forespørsel står i veien");
    expect(said.message).toMatch(/^Summer er planlagt til .*juni 2026/);
    expect(`${said.message} ${said.hint}`).not.toContain("0195f3b0");
    expect(said.request).toMatchObject({ id: "0195f3b0", title: "Summer" });
  });

  it("names nothing of one the person has no access to", () => {
    const said = describeProblem(refusal({ cause: { code: "validation", reason: "requiredMissing" } }), en);
    expect(said.message).toBe("A scheduled request that you don't have access to couldn't be published after this change.");
    expect(said.request).toBeNull();
  });

  it("is told in words among other errors too", () => {
    const error = { pointer: "/scheduled/0195f3b0", code: "requiredMissing", message: "The changeset 'Summer' (0195f3b0) would fail." };
    expect(errorText({ pointer: "/fields/slug", code: "fieldConflict", message: "Changed on both sides" }, nb)).toBe("Endret begge steder");
    expect(errorText(error, en)).toBe("A scheduled request couldn't be published after this change.");
  });
});
