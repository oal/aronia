import { aroniaUrl, createClient } from "@aronia-cms/client";
import { schema, type Schema } from "../aronia.gen";

/**
 * The Query API client. Server-only: it runs inside server functions, so ARONIA_URL and a read token never reach the
 * browser.
 */
export const cms = createClient<Schema>({
  // ARONIA_URL. The address here is for development only: elsewhere the front end doesn't start without the variable.
  baseUrl: aroniaUrl("http://localhost:5180"),
  schema,
  ...(process.env["ARONIA_READ_TOKEN"] ? { token: process.env["ARONIA_READ_TOKEN"] } : {}),
});
