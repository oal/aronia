// The entries a diff references, as the page reads them: one path in two sites is no address to tell them apart by.
import { cleanup, renderHook, waitFor } from "@testing-library/react";
import { afterEach, expect, it } from "vitest";
import { useReferenceTitles } from "../src/components/useTitles.js";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient } from "../testing/fakeHost.js";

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
  const { result } = renderHook(() => useReferenceTitles(values), { wrapper: ({ children }) => <FakeAdmin services={services} queries={queries}>{children}</FakeAdmin> });
  await waitFor(() => expect(result.current.size).toBe(5));
  expect([1, 2, 3, 4, 5].map((n) => { const read = result.current.get(id(n)); return read ? read.url : read; })).toEqual([null, null, "/about", null, null]);
  expect(result.current.get(id(5))).toBeNull();
});
