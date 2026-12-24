import { readFileSync } from "node:fs";
import { describe, expect, it, vi } from "vitest";
import { cmsUrlOf } from "../src/cms-url.js";
import { ARONIA_URL_MISSING, checkedFrameAncestors, contentSecurityPolicy, createClient, localImages, secureHeaders, withImagesFrom, type ContentSecurity } from "../src/index.js";

// The headers of a site's pages, which Aronia.Razor has in C# too: both run tests/fixtures/security/cases.json (FixtureTests in
// tests/Aronia.Razor.Tests).
interface Cases {
  policies: { name: string; allow: ContentSecurity; development: boolean; policy: string }[];
  refusedSources: string[];
  headers: { name: string; headers: Record<string, string>; policy: string | null; frameAncestors?: string[]; adminOrigin: string | null; sent: Record<string, string | null> }[];
}

const cases = JSON.parse(readFileSync(new URL("../../../tests/fixtures/security/cases.json", import.meta.url), "utf8")) as Cases;

describe("a site's protective headers", () => {
  it.each(cases.policies)("allows $name", ({ allow, development, policy }) => expect(contentSecurityPolicy(allow, { development })).toBe(policy));

  it.each(cases.refusedSources)("refuses %j as a source", (source) => expect(() => contentSecurityPolicy({ scripts: [source] })).toThrow(/isn't one source/));

  it.each(cases.refusedSources)("refuses %j as who may frame the site", (source) => expect(() => checkedFrameAncestors([source])).toThrow(/isn't one source/));

  it.each(cases.headers)("sends them on $name", ({ headers: own, policy, frameAncestors = [], adminOrigin, sent }) => {
    const headers = new Headers(own);
    secureHeaders(headers, { policy, frameAncestors, adminOrigin });
    for (const [name, value] of Object.entries(sent)) expect(headers.get(name), name).toBe(value);
  });

  it("names a page's own scripts by hash", () => {
    expect(contentSecurityPolicy({ scripts: ["https://js.example.com"] }, { scriptHashes: ["sha256-AAAA"] })).toContain("script-src 'self' 'sha256-AAAA' https://js.example.com;");
  });

  it("names the CMS for images only where both are on this machine", () => {
    expect(localImages("http://localhost:3000/about", "http://localhost:5180")).toBe("http://localhost:5180");
    expect(localImages("http://docs.localhost:3000/", "http://127.0.0.1:5180/")).toBe("http://127.0.0.1:5180");
    expect(localImages("https://www.example.com/", "http://localhost:5180")).toBeNull();
    expect(localImages("http://localhost:3000/", "http://cms:8080")).toBeNull();
    expect(localImages("http://localhost:3000/", "nonsense")).toBeNull();
    expect(withImagesFrom("default-src 'self'; img-src 'self'; media-src 'self'", "http://localhost:5180")).toBe("default-src 'self'; img-src http://localhost:5180 'self'; media-src http://localhost:5180 'self'");
  });
});

describe("the CMS's address", () => {
  it("is the client's, which says the same without one", () => {
    expect(createClient({ baseUrl: "https://cms.example.com/" }).forSite("main").withToken("arr_x").baseUrl).toBe("https://cms.example.com");
    vi.stubEnv("ARONIA_URL", undefined);
    expect(() => createClient({ baseUrl: process.env["ARONIA_URL"]! })).toThrow(ARONIA_URL_MISSING);
    vi.stubEnv("ARONIA_URL", "https://cms.example.com");
    expect(() => createClient({ baseUrl: "" })).toThrow(/needs a baseUrl/);
    vi.unstubAllEnvs();
  });

  it("is ARONIA_URL, and has a default in development only", () => {
    expect(cmsUrlOf({ ARONIA_URL: "https://cms.example.com" }, false, "http://localhost:5180")).toBe("https://cms.example.com");
    expect(cmsUrlOf({}, true, "http://localhost:5180")).toBe("http://localhost:5180");
    expect(cmsUrlOf({ NODE_ENV: "test", VITEST: "true" }, false, "http://localhost:5180")).toBe("http://localhost:5180");
    for (const env of [{}, { NODE_ENV: "production" }, { NODE_ENV: "test" }, { ARONIA_URL: "" }]) expect(() => cmsUrlOf(env, false, "http://localhost:5180")).toThrow(ARONIA_URL_MISSING);
  });
});
