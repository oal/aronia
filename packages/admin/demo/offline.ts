// The demonstration's last answer: a call none of its in-memory hosts implements is a feature the demo doesn't
// carry, so say that instead of leaving the fake host's bare "Not found". Only the demo wraps its handler with this;
// the app's real admin and the tests' fake host keep their usual answers.
import type { Answer, Handler, Json } from "../testing/fakeHost.js";

/** The problem the demo answers with when a feature isn't part of it. */
export const DEMO_OFFLINE: Json = {
  type: "about:blank",
  title: "Not available in this demonstration",
  status: 501,
  code: "refused",
  reason: "demoOffline",
  detail: "This demo is running offline for demonstration purposes, so this feature is not available here.",
  hint: "Everything in this demo lives in memory for this page and resets when you reload.",
};

const offline = (): Answer => ({ status: 501, body: DEMO_OFFLINE });

function isNotFound(body: Json): boolean {
  return typeof body === "object" && body !== null && !Array.isArray(body) && body["code"] === "not_found";
}

/** Wraps a demonstration host so what it can't answer reads as a demonstration notice, not "Not found". */
export function offlineDemo(handler: Handler): Handler {
  return async (call) => {
    const answer = await handler(call);
    if (answer === undefined) return offline();
    if ("status" in answer && answer.status === 404 && "body" in answer && isNotFound(answer.body)) return offline();
    return answer;
  };
}
