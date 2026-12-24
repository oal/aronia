// The entries a diff references, as the page reads them: one path in two sites is no address to tell them apart by.
import { cleanup, renderHook, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { useReferenceTitles } from "../src/components/useTitles.js";
import { FakeAdmin, fakeHost, problem, servicesFor, testQueryClient, type Answer } from "../testing/fakeHost.js";

afterEach(cleanup);

const id = (n: number) => `0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e0${n}`;

it("reads each entry's title and address, and leaves out an address two of them have", async () => {
  const urls: { [id: string]: string | null } = { [id(1)]: "/guide", [id(2)]: "/guide", [id(3)]: "/about", [id(4)]: null };
  const host = fakeHost((call) => {
    const entry = Object.keys(urls).find((key) => call.path.startsWith(`/api/authoring/v1/entries/${key}`));
    return entry ? { status: 200, body: { id: entry, type: "page", locale: null, sys: { title: "Guide", url: urls[entry]! }, fields: {} } } : undefined;
  });
  const services = servicesFor(host);
  const queries = testQueryClient();
  const values = [1, 2, 3, 4, 5].map((n) => ({ id: id(n), type: "page" }));
  const { result } = renderHook(() => useReferenceTitles(values, null), { wrapper: ({ children }) => <FakeAdmin services={services} queries={queries}>{children}</FakeAdmin> });
  await waitFor(() => expect(result.current.size).toBe(5));
  expect([1, 2, 3, 4, 5].map((n) => { const read = result.current.get(id(n)); return read ? read.url : read; })).toEqual([null, null, "/about", null, null]);
  expect(result.current.get(id(5))).toBeNull();
});

describe("in a changeset", () => {
  const CHANGESET = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9ec1";
  const gone = problem(404, "not_found", "entry", "There is no such entry.", "");
  const down = problem(503, "unavailable", "unreachable", "Try again.", "");
  const entry = (n: number, title: string, url: string | null, site: string | null = null): Answer => ({ status: 200, body: { id: id(n), type: "page", locale: "en", sys: { title, url, site }, fields: {} } });
  const page = (n: number, url: string | null): Answer => ({ status: 200, body: { site: "main", changeset: CHANGESET, items: [{ id: id(n), url }], next: null } });

  /** What entry 1 reads as in the changeset, by how each read is answered: in the changeset, outside it, its place in the tree. */
  async function read(within: Answer, outside: Answer, tree?: Answer) {
    const host = fakeHost((call) => {
      const url = new URL(call.path, "http://localhost");
      const inside = url.searchParams.get("changeset") === CHANGESET;
      if (url.pathname === `/api/authoring/v1/entries/${id(1)}`) return inside ? within : outside;
      if (url.pathname === "/api/authoring/v1/sites/main/tree") return inside && url.searchParams.get("root") === id(1) ? tree : undefined;
      return undefined;
    });
    const services = servicesFor(host);
    const queries = testQueryClient();
    const values = [{ id: id(1), type: "page" }];
    const { result } = renderHook(() => useReferenceTitles(values, CHANGESET), { wrapper: ({ children }) => <FakeAdmin services={services} queries={queries}>{children}</FakeAdmin> });
    await waitFor(() => expect(result.current.size).toBe(1), { timeout: 10_000 });
    return result.current.get(id(1));
  }

  it("has the title and address the changeset gives an entry, also one it creates", async () => {
    expect(await read(entry(1, "Guide", null, "main"), gone, page(1, "/guide"))).toEqual({ title: "Guide", type: "page", url: "/guide" });
    expect(await read(entry(1, "New name", "/old", "main"), entry(1, "Old name", "/old", "main"), page(1, "/new"))).toEqual({ title: "New name", type: "page", url: "/new" });
    // Not a page in the tree: its own address.
    expect(await read(entry(1, "News", "/news/a", "main"), gone, gone)).toEqual({ title: "News", type: "page", url: "/news/a" });
    // An address that wasn't answered isn't guessed.
    expect(await read(entry(1, "Guide", "/old", "main"), gone, down)).toEqual({ title: "Guide", type: "page", url: null });
  });

  it("falls back to the entry outside the changeset, and only then can't be read", async () => {
    expect(await read(gone, entry(1, "Guide", "/guide", "main"))).toEqual({ title: "Guide", type: "page", url: "/guide" });
    expect(await read(gone, gone)).toBeNull();
    const refused = problem(403, "refused", "permission", "Not yours to read.", "");
    expect(await read(refused, refused)).toBeNull();
  });

  it("says a read that failed failed, whichever it was", async () => {
    const failed = { title: null, type: null, url: null, failed: true };
    expect(await read(down, gone)).toEqual(failed);
    expect(await read(gone, down)).toEqual(failed);
  });
});
