import { aroniaMiddleware } from "../../../dist/index.js";
import { cms } from "./cms";

export const onRequest = aroniaMiddleware(cms, { baseUrl: "https://cms.example.com", fetch: cms.fetch });
