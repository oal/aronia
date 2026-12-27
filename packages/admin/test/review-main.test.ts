// What leads in the bar of a review, for each state and what the person may do (model/review.ts). The core decides every
// call; this only holds that the bar leads with what fits the state, and never hides a decision.
import { describe, expect, it } from "vitest";
import { changesetOffers, reviewMain, type ReviewMainInput } from "../src/model/review.js";

const everything = () => true;
const at = (state: string, more: Partial<ReviewMainInput> = {}, may: (operation: string) => boolean = everything) =>
  reviewMain({ state, approved: state === "approved", entries: 2, offers: changesetOffers(state, may), canApprove: false, canReject: false, stopped: false, ...more });

describe("reviewMain", () => {
  it("leads with Approve for the person who may, before an approval, also when something stops publishing", () => {
    expect(at("in_review", { canApprove: true, canReject: true })).toMatchObject({ main: "approve", beside: "reject" });
    expect(at("in_review", { canApprove: true, canReject: true, stopped: true })).toMatchObject({ main: "approve", beside: "reject" });
    expect(at("approved", { approved: true, canApprove: true })).toMatchObject({ main: "publish", beside: "schedule" });
  });

  it("leads to what stops it, and to the approval that was asked for", () => {
    expect(at("open", { stopped: true }).main).toBe("fix");
    expect(at("in_review")).toMatchObject({ main: null, beside: "publish", says: "review.bar.waiting" });
    expect(at("in_review", {}, () => false)).toMatchObject({ main: null, beside: null, says: "review.bar.waiting" });
    expect(at("open")).toMatchObject({ main: "publish", beside: "requestReview" });
  });

  it("says the state where there is nothing to do, or nothing this person may", () => {
    expect(at("published")).toMatchObject({ main: null, beside: null, says: "state.published" });
    expect(at("abandoned")).toMatchObject({ main: null, beside: null, says: "state.abandoned" });
    expect(at("scheduled")).toMatchObject({ main: null, beside: "unschedule", says: "state.scheduled" });
    expect(at("failed").main).toBe("unschedule");
    expect(at("open", { entries: 0 }).main).toBe("addEntry");
    expect(at("open", {}, () => false)).toMatchObject({ main: null, beside: null, says: "review.bar.open" });
    expect(at("open", { entries: 0 }, () => false)).toMatchObject({ main: null, says: "review.bar.empty" });
    expect(at("scheduled", {}, () => false)).toMatchObject({ main: null, beside: null });
  });
});
