// entries.publish with `with` for the fake hosts, which know how to publish one entry: each entry's own answer, put together
// as the core puts them (docs/spec/06-api.md#publishing-entries-together). A refusal about an entry that must be live first is
// left out when that one goes along and has something to publish.
import type { Answer, Call, Handler, Json } from "./fakeHost.js";

type Body = { [key: string]: Json };

const bodyOf = (answer: Answer): Body => (answer && "body" in answer ? ((answer.body ?? {}) as Body) : {});
const statusOf = (answer: Answer) => answer?.status ?? 404;
const nothing = (answer: Answer) => statusOf(answer) === 200 && (bodyOf(answer)["published"] === null || ((bodyOf(answer)["warnings"] ?? []) as Body[]).some((w) => w["code"] === "nothingToPublish"));

/** What an entry's own answer says was published, where a fixture leaves it out. */
const publishedOf = (answer: Answer): Json => {
  if (nothing(answer)) return null;
  const { published, entry } = bodyOf(answer);
  const locale = ((entry ?? {}) as Body)["locale"] ?? null;
  return published ?? { version: "v2", number: 2, routes: [], parts: [{ locale, version: "v2", number: 2 }], locales: [locale] };
};

export function publishingTogether(handler: Handler): Handler {
  return async (call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const first = /\/entries\/([^/]+)\/publish$/.exec(url.pathname)?.[1];
    if (first === undefined || call.method !== "POST") return handler(call);
    const { with: others, ...own } = (call.body ?? {}) as Body;
    const together = Array.isArray(others) ? [...new Set(others as string[])].filter((e) => e !== first) : [];
    const ask = (entry: string, dry: boolean): Promise<Answer> => {
      const path = `${url.pathname.replace(first, entry)}${dry ? "?dryRun=true" : ""}`;
      return Promise.resolve(handler({ ...call, path, body: entry === first ? own : {} } satisfies Call));
    };
    if (together.length === 0) {
      const answer = await handler({ ...call, body: own });
      return statusOf(answer) === 200 ? { ...answer!, body: { ...bodyOf(answer), published: publishedOf(answer), ...(others === undefined ? {} : { with: [] }) } } as Answer : answer;
    }

    const dry = url.searchParams.get("dryRun") === "true";
    const entries = [first, ...together];
    const answers = new Map<string, Answer>();
    for (const entry of entries) answers.set(entry, await ask(entry, true));
    const errorsOf = (entry: string): Body[] => {
      const answer = answers.get(entry);
      if (statusOf(answer) < 400) return [];
      const body = bodyOf(answer);
      const errors = (body["errors"] ?? []) as Body[];
      if (errors.length === 0) return [{ pointer: "/entry", code: body["reason"] ?? "entry", message: body["detail"] ?? "", entry }];
      const met = (e: Body) => (e["code"] === "requiredRefNotLive" || e["code"] === "parentNotLive") && entries.includes(String(e["target"])) && !nothing(answers.get(String(e["target"])));
      return errors.filter((e) => !met(e)).map((e) => ({ entry, ...e }));
    };
    const errors = entries.flatMap(errorsOf);
    // What an entry refers to and won't be live is warned about, unless it goes along and has something to publish.
    const warnings = entries.flatMap((entry) => ((bodyOf(answers.get(entry))["warnings"] ?? []) as Body[]).filter((w) => w["code"] === "refNotLive" && (!entries.includes(String(w["target"])) || nothing(answers.get(String(w["target"]))))));
    if (errors.length > 0) {
      const refused = answers.get(String(errors[0]!["entry"]))!;
      return { status: statusOf(refused), body: { ...bodyOf(refused), errors, warnings } };
    }
    if (!dry) for (const entry of entries) if (statusOf(answers.get(entry)) === 200) answers.set(entry, await ask(entry, false));
    const part = (entry: string) => {
      const answer = answers.get(entry);
      return { changes: bodyOf(answer)["changes"] ?? [], published: publishedOf(answer), unchanged: nothing(answer) };
    };
    return {
      status: 200,
      ...(dry ? { headers: { "aronia-confirm-token": `ct_${entries.length}` } } : {}),
      body: {
        draft: null,
        sideEffects: [],
        links: { preview: null, admin: null, live: null },
        undo: null,
        ...(statusOf(answers.get(first)) === 200 ? bodyOf(answers.get(first)) : {}),
        ...part(first),
        warnings,
        with: together.map((entry) => ({ entry, type: ((bodyOf(answers.get(entry))["entry"] ?? {}) as Body)["type"] ?? "", ...part(entry) })),
        dryRun: dry,
      },
    };
  };
}
