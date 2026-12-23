import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { cmsUrlOf } from "../src/cms-url.js";
import { ARONIA_URL_MISSING, contentSecurityPolicy, localImages, secureHeaders, withImagesFrom, type ContentSecurity } from "../src/index.js";

// The headers of a site's pages, which Aronia.Razor has in C# too: both run tests/fixtures/security/cases.json (FixtureTests in
// tests/Aronia.Razor.Tests).
interface Cases {
  policies: { name: string; allow: ContentSecurity; development: boolean; policy: string }[];
  refusedSources: string[];
  headers: { name: string; headers: Record<string, string>; policy: string | null; adminOrigin: string | null; sent: Record<string, string | null> }[];
}

const cases = JSON.parse(readFileSync(new URL("../../../tests/fixtures/security/cases.json", import.meta.url), "utf8")) as Cases;

describe("a site's protective headers", () => {
  it.each(cases.policies)("allows $name", ({ allow, development, policy }) => expect(contentSecurityPolicy(allow, { development })).toBe(policy));

  it.each(cases.refusedSources)("refuses %j as a source", (source) => expect(() => contentSecurityPolicy({ scripts: [source] })).toThrow(/isn't one source/));

  it.each(cases.headers)("sends them on $name", ({ headers: own, policy, adminOrigin, sent }) => {
    const headers = new Headers(own);
    secureHeaders(headers, { policy, adminOrigin });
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
  it("is ARONIA_URL, and has a default in development only", () => {
    expect(cmsUrlOf({ ARONIA_URL: "https://cms.example.com" }, false, "http://localhost:5180")).toBe("https://cms.example.com");
    expect(cmsUrlOf({}, true, "http://localhost:5180")).toBe("http://localhost:5180");
    expect(cmsUrlOf({ NODE_ENV: "test" }, false, "http://localhost:5180")).toBe("http://localhost:5180");
    for (const env of [{}, { NODE_ENV: "production" }, { ARONIA_URL: "" }]) expect(() => cmsUrlOf(env, false, "http://localhost:5180")).toThrow(ARONIA_URL_MISSING);
  });
});
