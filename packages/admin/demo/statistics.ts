// The Statistics section for the demonstration's worlds: a site's numbers and findings, from the same made-up counts the
// stories show (testing/statisticsFixtures.ts). What is dismissed stays dismissed, and Undo brings it back, for the life
// of the page.
import type { Answer, Call, Json } from "../testing/fakeHost.js";
import { createStatisticsHost, librarySeed, redirectTypeDef, statisticsOperations, type StatisticsSeed } from "../testing/statisticsFixtures.js";
import { ids, SITE } from "./content.js";

export { statisticsOperations };

/** The journal's: one article in two languages. */
const journalSeed: StatisticsSeed = {
  site: SITE,
  origin: "https://journal.example.com",
  locale: "en",
  pages: [
    { id: ids.article, type: "article", title: "A weekend in Bergen", path: "/journal/a-weekend-in-bergen", views: 1284, change: 0.34, fetches: 156, published: 5, fetched: 12, filters: ["rising", "changedSinceAiSearch"], searches: [["bergen", 61], ["fish market", 14]] },
    { id: ids.article, type: "article", title: "En helg i Bergen", locale: "nb", path: "/nb/journal/en-helg-i-bergen", views: 417, change: -0.11, fetches: 38, published: 30, fetched: 6, searches: [["bryggen", 17]] },
  ],
  findings: (ref, day) => [
    { id: "f1", kind: "searchWithoutResults", count: 41, unit: "searches", locale: "en", term: "night train", results: 0, clicks: 0 },
    { id: "f2", kind: "changedSinceAiSearch", count: 156, unit: "fetches", locale: "en", entry: ref(ids.article), published: day(5), lastAiSearchFetch: { bot: "OAI-SearchBot", at: day(12) } },
  ],
};

const seeds = { journal: journalSeed, library: librarySeed };

export function createDemoStatistics(world: keyof typeof seeds): (call: Call) => Answer {
  return createStatisticsHost(seeds[world]);
}

/** A model's manifest with a redirect type, so an address that leads nowhere can be answered with one. */
export function withRedirects(manifest: Json): Json {
  const model = manifest as { [key: string]: Json };
  return { ...model, types: [...(model["types"] as Json[]), redirectTypeDef] };
}
