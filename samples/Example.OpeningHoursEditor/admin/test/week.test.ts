import { describe, expect, it } from "vitest";
import { messages } from "../src/messages";
import { CLOSED, hoursOf, isOpen, suggestedHours, usualTargets, usualWeek, withHours } from "../src/week";

const late = { opens: "11:00:00", closes: "20:00:00" };

describe("a week's hours", () => {
  it("starts open on weekdays and closed in the weekend", () => {
    const week = usualWeek();
    expect(hoursOf(week, "friday")).toEqual({ opens: "09:00:00", closes: "17:00:00" });
    expect(isOpen(hoursOf(week, "saturday"))).toBe(false);
  });

  it("reads a day that is missing as closed", () => {
    expect(hoursOf({}, "monday")).toEqual(CLOSED);
    expect(hoursOf({ monday: null }, "monday")).toEqual(CLOSED);
  });

  it("opens a day with the hours of the open day nearest before it, then after it", () => {
    const week = withHours(usualWeek(), ["thursday"], late);
    expect(suggestedHours(withHours(week, ["friday"], CLOSED), "saturday")).toEqual(late);
    expect(suggestedHours(withHours({}, ["sunday"], late), "monday")).toEqual(late);
    expect(suggestedHours({}, "monday")).toEqual({ opens: "09:00:00", closes: "17:00:00" });
  });

  it("copies to the rest of the weekdays, or the other day of the weekend", () => {
    expect(usualTargets("tuesday")).toEqual(["monday", "wednesday", "thursday", "friday"]);
    expect(usualTargets("saturday")).toEqual(["sunday"]);
  });
});

it("has every text in every language", () => {
  for (const texts of Object.values(messages)) expect(Object.keys(texts)).toEqual(Object.keys(messages.en));
});
