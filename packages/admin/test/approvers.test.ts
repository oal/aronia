// Who can approve, in words: the names the core gives, the rest as a number, and never anything else about them.
import { describe, expect, it } from "vitest";
import { approversText, whoCan, type Approvers } from "../src/components/Approvers.js";
import { createI18n } from "../src/i18n/i18n.js";
import { demoHost } from "../demo/host.js";

const of = (names: string[], count = names.length, you = false): Approvers => ({ names, count, you });

describe("who can approve", () => {
  it.each<[string, Approvers, string, string]>([
    ["one", of(["Kari Nord"]), "Kari Nord can approve this.", "Kari Nord kan godkjenne dette."],
    ["two", of(["Kari Nord", "Ola Berg"]), "Kari Nord or Ola Berg can approve this.", "Kari Nord eller Ola Berg kan godkjenne dette."],
    ["one more than is named", of(["Anna Aas", "Kari Nord", "Ola Berg"], 4), "Anna Aas, Kari Nord, Ola Berg, or 1 other can approve this.", "Anna Aas, Kari Nord, Ola Berg eller 1 annen kan godkjenne dette."],
    ["many, and the person", of(["Anna Aas", "Kari Nord", "Ola Berg"], 12, true), "Anna Aas, Kari Nord, Ola Berg, 9 others, or you can approve this.", "Anna Aas, Kari Nord, Ola Berg, 9 andre eller du kan godkjenne dette."],
    ["people without a name", of([], 2), "2 people can approve this.", "2 personer kan godkjenne dette."],
    ["one without a name, and the person", of([], 1, true), "1 other person or you can approve this.", "1 annen person eller du kan godkjenne dette."],
    ["people without a name, and the person", of([], 2, true), "2 other people or you can approve this.", "2 andre eller du kan godkjenne dette."],
    ["only the person", of([], 0, true), "Only you can approve this.", "Bare du kan godkjenne dette."],
    ["nobody", of([]), "No one has permission to approve this yet. Ask an administrator to grant approval access.", "Ingen har tillatelse til å godkjenne dette ennå. Be en administrator gi godkjenningstilgang."],
  ])("%s", (_, approvers, en, nb) => {
    expect(approversText(approvers, createI18n("en"))).toBe(en);
    expect(approversText(approvers, createI18n("nb"))).toBe(nb);
  });

  it("has no names to give for nobody, or for people without one", () => {
    expect(whoCan(of([]), createI18n("en"))).toBeNull();
    expect(whoCan(of([], 2), createI18n("en"))).toBeNull();
  });

  it("is answered by the demonstration", async () => {
    const { handler } = demoHost();
    const answer = await handler({ method: "POST", path: "/api/authoring/v1/entries/approvers", body: { entries: [] }, authorization: null, idempotencyKey: null, file: null, confirmToken: null });
    expect(answer).toMatchObject({ status: 200, body: { approvers: { names: ["Nora Berg"], count: 1, you: true } } });
  });
});
