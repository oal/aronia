import { createClient } from "@aronia-cms/client";
import { aroniaMiddleware } from "../../../src/index.js";

// The CMS's address from a setting of the site's own: only the client is given it.
export const onRequest = aroniaMiddleware(createClient({ baseUrl: process.env["CMS_ADDRESS"]!, site: "main" }), { cache: null, frameAncestors: ["https://partner.example.com"] });
