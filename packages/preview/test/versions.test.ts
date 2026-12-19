import { describe, expect, it } from "vitest";
import { checkPreviewToken, type PreviewSession } from "../src/index.js";

/** A CMS whose preview check answers the given session. */
function answering(body: unknown): typeof fetch {
  return async () => new Response(JSON.stringify(body), { headers: { "Content-Type": "application/json" } });
}

const base = { kind: "preview", site: "main", changesets: [], shared: false, published: false, expiresAt: null, adminOrigin: null };

describe("a version overlay's preview session (M24-B)", () => {
  it("keeps the changeset and side a token reads", async () => {
    const session = await checkPreviewToken("arp_x", {
      baseUrl: "https://cms.example.com",
      fetch: answering({ ...base, versions: { changeset: "0195-cs", side: "before" } }),
    });
    expect(session.versions).toEqual({ changeset: "0195-cs", side: "before" });
    expect(session.published).toBeUndefined();
  });

  it("leaves them out for any other token, or a side it doesn't know", async () => {
    const plain: PreviewSession = await checkPreviewToken("arp_x", { baseUrl: "https://cms.example.com", fetch: answering({ ...base, versions: null }) });
    expect(plain.versions).toBeUndefined();
    const odd = await checkPreviewToken("arp_x", { baseUrl: "https://cms.example.com", fetch: answering({ ...base, versions: { changeset: "x", side: "during" } }) });
    expect(odd.versions).toBeUndefined();
  });
});
