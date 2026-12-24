import { aroniaUrl, createClient } from "@aronia-cms/client";
import { documents } from "../aronia.documents.gen";
import { schema, type Schema } from "../aronia.gen";

/**
 * The Query API client. Server-only: it runs inside server functions, so ARONIA_URL and the read token never reach
 * the browser. `documents` are the trusted GraphQL documents codegen extracted: `graphql` sends their ids in production.
 */
export const cms = createClient<Schema>({
  // ARONIA_URL. The address here is for development only: elsewhere the front end doesn't start without the variable.
  baseUrl: aroniaUrl("http://localhost:5180"),
  schema,
  documents,
  ...(process.env["ARONIA_READ_TOKEN"] ? { token: process.env["ARONIA_READ_TOKEN"] } : {}),
});
