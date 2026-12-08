import { createClient } from "@aronia-cms/client";
import { schema, type Schema } from "./aronia.gen";

/**
 * The Query API client. Server-only: pages render on the server, so ARONIA_URL and a read token never reach the
 * browser.
 */
export const cms = createClient<Schema>({
  baseUrl: process.env["ARONIA_URL"] ?? "http://localhost:5180",
  schema,
  ...(process.env["ARONIA_READ_TOKEN"] ? { token: process.env["ARONIA_READ_TOKEN"] } : {}),
});
