// A tab ignores its own matched-list announcement and takes another tab's.
import { afterEach, describe, expect, it } from "vitest";
import { announceLanguagesChanged, onLanguagesChanged, receiveLanguagesChanged } from "../src/editor/matchedChanges.js";

afterEach(() => {
  // Listeners are stopped by each test.
});

describe("matched language announcements", () => {
  it("ignores this tab's own announcement and takes another tab's", async () => {
    const heard: string[] = [];
    const stop = onLanguagesChanged((change) => heard.push(change.locales.join(",")));
    announceLanguagesChanged({ entry: "e1", changeset: null, locales: ["nb"] });
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(heard).toEqual([]);
    receiveLanguagesChanged({ entry: "e1", changeset: null, locales: ["sv"] });
    expect(heard).toEqual(["sv"]);
    stop();
  });
});
