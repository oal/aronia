// The tabs of one browser share the person's edit lease: closing one tab mustn't release it while another still has
// the same form open (docs/spec/13-admin.md#edit-leases).
import { describe, expect, it } from "vitest";
import { TabPresence } from "../src/editor/lease.js";

const tick = () => new Promise((r) => setTimeout(r, 20));

describe("tab presence", () => {
  it("knows another tab has the same form open, and when it closes", async () => {
    const one = new TabPresence();
    const two = new TabPresence();
    one.open("e|en|");
    await tick();
    expect(one.shared("e|en|")).toBe(false);
    two.open("e|en|");
    await tick();
    // The later tab hears the earlier one answer, the earlier one hears the later one open.
    expect(one.shared("e|en|")).toBe(true);
    expect(two.shared("e|en|")).toBe(true);
    expect(one.shared("e|nb|")).toBe(false);
    two.close("e|en|");
    await tick();
    expect(one.shared("e|en|")).toBe(false);
  });

  it("counts the same form open twice in one tab", () => {
    const one = new TabPresence();
    one.open("x");
    one.open("x");
    expect(one.shared("x")).toBe(true);
    one.close("x");
    expect(one.shared("x")).toBe(false);
  });
});
