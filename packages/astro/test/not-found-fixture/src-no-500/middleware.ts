import { aroniaMiddleware } from "../../../dist/index.js";
import { cms, cmsFetch } from "../src/cms";

export const onRequest = aroniaMiddleware(cms, { baseUrl: "https://cms.example.com", fetch: cmsFetch, cache: null });
