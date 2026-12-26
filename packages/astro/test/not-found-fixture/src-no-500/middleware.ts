import type { MiddlewareHandler } from "astro";
import { aroniaMiddleware } from "../../../dist/index.js";
import { cms, cmsFetch } from "../src/cms";

const aronia = aroniaMiddleware(cms, { baseUrl: "https://cms.example.com", fetch: cmsFetch, cache: null });

// The instance the test started (test/not-found.test.ts), so it can tell this server's answers from another's on a
// reused port.
export const onRequest: MiddlewareHandler = async (context, next) => {
  const response = await aronia(context, next);
  const instance = process.env["FIXTURE_INSTANCE"];
  if (instance) response.headers.set("X-Fixture-Instance", instance);
  return response;
};
