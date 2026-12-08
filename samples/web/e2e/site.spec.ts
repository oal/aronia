import { expect, test } from "./fixtures";
import { seed } from "./seed";

test.describe.configure({ mode: "parallel" });

const heading = (page: import("@playwright/test").Page) => page.getByRole("heading", { level: 1 });

// Four tests change the same field at once, each in its worker's changeset: each sees only its own draft.
for (const n of [1, 2, 3, 4]) {
  test(`a draft in the worker's changeset shows through its preview only (${n})`, async ({ cms, page, browser }, testInfo) => {
    const mine = `Hello from worker ${testInfo.workerIndex}, test ${n}`;
    await cms.update(seed.refs.greeting, { heading: mine }, { locale: "en" });
    await page.goto("/playground/greeting");
    await expect(heading(page)).toHaveText(mine);
    // The query client the fixture gives reads the same stack.
    const read = await cms.query.resolve("/playground/greeting");
    expect(read.kind === "entry" && read.entry.type === "landingPage" ? read.entry.fields.heading : null).toBe(mine);
    // Outside preview, the published page.
    const visitor = await browser.newContext();
    const published = await visitor.newPage();
    await published.goto("/playground/greeting");
    await expect(heading(published)).toHaveText("Hello");
    await visitor.close();
  });
}

test("a page created in the worker's changeset exists only in its preview", async ({ cms, page, browser }, testInfo) => {
  const slug = `draft-w${testInfo.workerIndex}`;
  await cms.create("landingPage", { slug, heading: `Draft page ${testInfo.workerIndex}` }, { parent: seed.refs.playground, locale: "en" });
  await page.goto(`/playground/${slug}`);
  await expect(heading(page)).toHaveText(`Draft page ${testInfo.workerIndex}`);
  const visitor = await browser.newContext();
  const response = await (await visitor.newPage()).goto(`/playground/${slug}`);
  expect(response?.status()).toBe(404);
  await visitor.close();
});

test("published state comes from the worker's sandbox, seen by everyone", async ({ cms, sandbox, browser }) => {
  await cms.create("landingPage", { slug: "live", heading: "Live in the sandbox" }, { published: true });
  const visitor = await browser.newContext();
  const page = await visitor.newPage();
  await page.goto(`/playground/${sandbox.name}/live`);
  await expect(heading(page)).toHaveText("Live in the sandbox");
  await visitor.close();
});

test("keep: true leaves a published page behind", async ({ cms }, testInfo) => {
  await cms.create("landingPage", { slug: `kept-w${testInfo.workerIndex}`, heading: "Kept" }, { published: true, keep: true, parent: seed.refs.playground });
});

test.describe("without preview", () => {
  test.use({ aroniaPreview: false });

  test("the browser sees published content", async ({ cms, page }) => {
    await cms.update(seed.refs.greeting, { heading: "Not for visitors" }, { locale: "en" });
    await page.goto("/playground/greeting");
    await expect(heading(page)).toHaveText("Hello");
  });
});
