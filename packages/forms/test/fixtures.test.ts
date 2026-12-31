// The shared contract cases (tests/fixtures/forms), the same files Aronia.Forms.Razor's FormsFixtureTests runs:
// posted bodies, the same-origin rule, the answers and the sent cookie, and the visitor message texts.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import {
  bypassesFormCache,
  ENGLISH_MESSAGES,
  FORM_ENDPOINT,
  formatMessage,
  FormBodyError,
  isLocalPath,
  isSameOriginPost,
  messagesFor,
  NORWEGIAN_MESSAGES,
  parseSubmission,
  readSubmission,
  SENT_COOKIE,
  SENT_COOKIE_MAX_AGE,
  SENT_QUERY,
  sentCookieHeader,
  sentCookieValue,
  showsSentMessage,
  summaryItemText,
  withParameter,
} from "../src/index.js";

const root = join(import.meta.dirname, "../../..", "tests/fixtures/forms");
const fixture = <T>(name: string): T => JSON.parse(readFileSync(join(root, name), "utf8")) as T;

interface BodiesFixture {
  form: string;
  id: string;
  cases: {
    name: string;
    mode: "site" | "cms";
    contentType: string;
    body: string;
    expectedStatus?: number;
    expected?: {
      id: string | null;
      form: string;
      site: string | null;
      locale: string;
      page: string;
      instance: string;
      answers: Record<string, string[]>;
      hidden: string | null;
      previewToken: string | null;
    };
  }[];
}

interface OriginFixture {
  url: string;
  cases: { name: string; headers: Record<string, string>; sameOrigin: boolean }[];
}

interface MessagesFixture {
  en: Record<string, string>;
  nb: Record<string, string>;
}

interface AnswersFixture {
  endpoint: string;
  sentCookie: { name: string; value: string; maxAgeSeconds: number; path: string; httpOnly: boolean; sameSite: string; bypassesPageCache: boolean };
  responses: { name: string; kind: "json" | "html"; outcome: string; status: number; contentType?: string; cacheControl: string }[];
  sentQuery: { name: string; value: string; after: string; noStore: boolean; bypassesPageCache: boolean; canonicalWithoutParameter: boolean; messageNeedsCookieAndParameter: boolean };
  localPaths: {
    cases: { name: string; path: string; local: boolean }[];
    jsonSent: { localSuccessPage: string; kept: string; otherSuccessPage: string; refused: null };
  };
}

interface SummaryFixture {
  cases: { name: string; label: string; message: string; text: string }[];
}

describe("messages.json", () => {
  const fixtureMessages = fixture<MessagesFixture>("messages.json");

  it("English and Norwegian match the fixture key for key and text for text", () => {
    for (const [locale, built] of [["en", ENGLISH_MESSAGES], ["nb", NORWEGIAN_MESSAGES]] as const) {
      const expected = fixtureMessages[locale];
      expect(Object.keys(built).sort()).toEqual(Object.keys(expected).sort());
      for (const [key, value] of Object.entries(expected)) {
        expect(built[key as keyof typeof built], `${locale}.${key}`).toBe(value);
      }
    }
  });

  it("picks a locale's messages, falls back to English, and lets a site add its own", () => {
    expect(messagesFor("en")).toEqual(ENGLISH_MESSAGES);
    expect(messagesFor("nb")).toEqual(NORWEGIAN_MESSAGES);
    expect(messagesFor("nb-NO")).toEqual(NORWEGIAN_MESSAGES);
    expect(messagesFor("no")).toEqual(NORWEGIAN_MESSAGES);
    expect(messagesFor("nn")).toEqual(NORWEGIAN_MESSAGES);
    expect(messagesFor("de")).toEqual(ENGLISH_MESSAGES);
    expect(messagesFor(null)).toEqual(ENGLISH_MESSAGES);
    const swedish = messagesFor("sv", { sv: { required: "Obligatoriskt.", sent: "Tack!" } });
    expect(swedish.required).toBe("Obligatoriskt.");
    expect(swedish.sent).toBe("Tack!");
    expect(swedish.email).toBe(ENGLISH_MESSAGES.email);
    expect(messagesFor("sv-SE", { sv: { required: "Obligatoriskt." } }).required).toBe("Obligatoriskt.");
  });

  it("replaces only the literal placeholders", () => {
    expect(formatMessage("Use at least {0} characters.", 2)).toBe("Use at least 2 characters.");
    expect(formatMessage("From {0} to {1}.", 1, 10)).toBe("From 1 to 10.");
    expect(formatMessage("Keep {2} and {x} and {0}.", "A")).toBe("Keep {2} and {x} and A.");
    expect(formatMessage("No placeholders", 1)).toBe("No placeholders");
  });
});

describe("bodies.json", () => {
  const fixtureBodies = fixture<BodiesFixture>("bodies.json");

  it.each(fixtureBodies.cases.map((c) => [c.name, c] as const))("%s", async (_, c) => {
    const options = { forms: c.mode === "site", requireSite: c.mode === "cms", requireId: c.mode === "cms" };
    if (c.expectedStatus !== undefined) {
      let thrown: unknown;
      try {
        parseSubmission(c.body, c.contentType, options);
      } catch (error) {
        thrown = error;
      }
      expect(thrown).toBeInstanceOf(FormBodyError);
      expect((thrown as FormBodyError).status).toBe(c.expectedStatus);
      expect((thrown as FormBodyError).message).not.toContain("/contact\0");
      expect((thrown as FormBodyError).message).not.toContain("a".repeat(200));
      // The Request path refuses the same way.
      const request = new Request("https://www.example.com/__aronia/form", { method: "POST", headers: { "Content-Type": c.contentType }, body: c.body });
      await expect(readSubmission(request, options)).rejects.toMatchObject({ name: "FormBodyError", status: c.expectedStatus });
      return;
    }
    const expected = c.expected!;
    for (const read of [
      parseSubmission(c.body, c.contentType, options),
      await readSubmission(new Request("https://www.example.com/__aronia/form", { method: "POST", headers: { "Content-Type": c.contentType }, body: c.body }), options),
    ]) {
      expect(read.id).toBe(expected.id);
      expect(read.form).toBe(expected.form);
      expect(read.site).toBe(expected.site);
      expect(read.locale).toBe(expected.locale);
      expect(read.page).toBe(expected.page);
      expect(read.instance).toBe(expected.instance);
      expect(read.hidden).toBe(expected.hidden);
      expect(read.previewToken).toBe(expected.previewToken);
      expect(Object.keys(read.answers).sort()).toEqual(Object.keys(expected.answers).sort());
      for (const [key, values] of Object.entries(expected.answers)) expect(read.answers[key]).toEqual(values);
    }
  });

  it("refuses a body over 256 KiB with 413", () => {
    const body = JSON.stringify({ form: fixtureBodies.form, locale: "en", page: "/contact", answers: { name: "a".repeat(256 * 1024) } });
    expect(() => parseSubmission(body, "application/json", { forms: true })).toThrowError(FormBodyError);
    try {
      parseSubmission(body, "application/json", { forms: true });
    } catch (error) {
      expect((error as FormBodyError).status).toBe(413);
    }
  });
});

describe("origin.json", () => {
  const fixtureOrigin = fixture<OriginFixture>("origin.json");

  it.each(fixtureOrigin.cases.map((c) => [c.name, c] as const))("%s", (_, c) => {
    const headers = new Map(Object.entries(c.headers).map(([name, value]) => [name.toLowerCase(), value]));
    expect(isSameOriginPost(fixtureOrigin.url, (name) => headers.get(name.toLowerCase()) ?? null)).toBe(c.sameOrigin);
  });
});

describe("answers.json", () => {
  const fixtureAnswers = fixture<AnswersFixture>("answers.json");
  const formId = "0195f0e0-0000-7000-8000-000000000001";

  it("names the endpoint and the sent cookie the fixture does", () => {
    expect(fixtureAnswers.endpoint).toBe(FORM_ENDPOINT);
    expect(fixtureAnswers.sentCookie.name).toBe(SENT_COOKIE);
    expect(fixtureAnswers.sentCookie.maxAgeSeconds).toBe(SENT_COOKIE_MAX_AGE);
    expect(fixtureAnswers.sentCookie.path).toBe("/");
    expect(fixtureAnswers.sentCookie.httpOnly).toBe(true);
    expect(fixtureAnswers.sentCookie.sameSite).toBe("Lax");
    expect(fixtureAnswers.sentCookie.bypassesPageCache).toBe(true);
    expect(sentCookieValue(formId, 0)).toBe(fixtureAnswers.sentCookie.value.replace("<formId>", formId).replace("<instance>", "0"));
    const header = sentCookieHeader(formId, 0, true);
    expect(header).toBe(`${SENT_COOKIE}=${formId}:0; Max-Age=60; Path=/; HttpOnly; SameSite=Lax; Secure`);
    expect(sentCookieHeader(formId, 0, false)).not.toContain("Secure");
    expect(sentCookieHeader(formId, 2, false)).toContain(`${SENT_COOKIE}=${formId}:2;`);
  });

  it("lists the answers every front end gives, and the statuses", () => {
    const allowed = new Set([200, 303, 400, 403, 404, 405, 413, 415, 422, 429, 503]);
    expect(fixtureAnswers.responses.length).toBeGreaterThanOrEqual(18);
    for (const response of fixtureAnswers.responses) {
      expect(["json", "html"], response.name).toContain(response.kind);
      expect(allowed.has(response.status), `${response.name}: ${response.status}`).toBe(true);
      expect(response.cacheControl, response.name).toBe("no-store");
      if (response.kind === "json") expect(response.contentType, response.name).toBe("application/json; charset=utf-8");
    }
  });

  it("keeps the message to the request with both the sent cookie and the form's query parameter", () => {
    const query = fixtureAnswers.sentQuery;
    expect(query.name).toBe(SENT_QUERY);
    expect(query.noStore).toBe(true);
    expect(query.bypassesPageCache).toBe(true);
    expect(query.canonicalWithoutParameter).toBe(true);
    expect(query.messageNeedsCookieAndParameter).toBe(true);
    const cookie = `${SENT_COOKIE}=${formId}:0`;
    const search = `?${SENT_QUERY}=abc`;
    const cookieOnly = `${SENT_COOKIE}=${formId}:0`;
    expect(showsSentMessage(cookie, search, formId, 0)).toBe(true);
    expect(showsSentMessage(cookieOnly, "", formId, 0)).toBe(false);
    expect(showsSentMessage(null, search, formId, 0)).toBe(false);
    expect(showsSentMessage(`${SENT_COOKIE}=other:0`, search, formId, 0)).toBe(false);
    expect(bypassesFormCache(cookieOnly, "")).toBe(true);
    expect(bypassesFormCache(null, search)).toBe(true);
    expect(bypassesFormCache(null, "")).toBe(false);
    const after = withParameter("/contact", SENT_QUERY, "abc");
    expect(after).toBe("/contact?aronia_form=abc");
    expect(query.after.replace("<posted page>", "/contact").replace("<random>", "abc")).toBe(after);
    expect(withParameter("/contact?aronia_form=old&x=1#top", SENT_QUERY, "abc")).toBe("/contact?x=1&aronia_form=abc#top");
    expect(withParameter("https://evil.example.net/", SENT_QUERY, "abc")).toBe("/?aronia_form=abc");
  });

  it("follows only a same-site path", () => {
    const localPaths = fixtureAnswers.localPaths;
    for (const c of localPaths.cases) {
      expect(isLocalPath(c.path), c.name).toBe(c.local);
    }
    expect(isLocalPath(localPaths.jsonSent.localSuccessPage)).toBe(true);
    expect(localPaths.jsonSent.kept).toBe(localPaths.jsonSent.localSuccessPage);
    expect(isLocalPath(localPaths.jsonSent.otherSuccessPage)).toBe(false);
    expect(localPaths.jsonSent.refused).toBeNull();
  });
});

describe("summary.json", () => {
  const fixtureSummary = fixture<SummaryFixture>("summary.json");

  it.each(fixtureSummary.cases.map((c) => [c.name, c] as const))("%s", (_, c) => {
    expect(summaryItemText(c.label, c.message)).toBe(c.text);
  });
});
