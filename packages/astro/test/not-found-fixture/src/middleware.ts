import { aroniaMiddleware } from "../../../dist/index.js";
import { cms, cmsFetch } from "./cms";

export const onRequest = aroniaMiddleware(cms, {
  baseUrl: "https://cms.example.com",
  fetch: cmsFetch,
  cache: null,
  stream: process.env["STREAM"] === "1",
  visitor: (context) => (context.request.headers.get("x-visitor") === "1" ? { groups: [] } : null),
});
