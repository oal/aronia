import { initGraphQLTada } from "gql.tada";
import type { introspection, AroniaScalars } from "../aronia.introspection.gen";

/**
 * gql.tada over the schema aronia codegen writes (aronia.introspection.gen.ts, from the model's manifest): documents
 * written with it are typed by the schema, and codegen extracts them as trusted documents (aronia.documents.gen.ts and
 * aronia.documents.json, which aronia graphql register sends to the host).
 */
export const graphql = initGraphQLTada<{ introspection: typeof introspection; scalars: AroniaScalars }>();

export type { FragmentOf, ResultOf, VariablesOf } from "gql.tada";
export { readFragment } from "gql.tada";
