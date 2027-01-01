// The content model that route preloads and link warming read outside React (router.tsx). AppRoot registers the tab's
// query client, API and language, so the decision always follows the active ["schema"] query: a schema refresh or
// replacement is seen by the next route load, without a module-level copy that can go stale.
import type { QueryClient } from "@tanstack/react-query";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { readForm, type FormModel } from "../../model/form.js";

export interface ContentModelSource {
  queries: QueryClient;
  api: AuthoringClient;
  language: string;
}

let source: ContentModelSource | null = null;

/** Registers the tab's query client, API and language for route preloads and link warming. */
export function setContentModelSource(next: ContentModelSource | null): void {
  source = next;
}

/** Lets go of a registration only if it is still the active one. */
export function releaseContentModelSource(used: ContentModelSource): void {
  if (source === used) source = null;
}

/** The query every page reads the content model from. */
export function contentModelQuery(api: AuthoringClient) {
  return { queryKey: ["schema"] as const, queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 };
}

function modelOf(data: AuthoringResult<"schema.get"> | undefined, language: string): FormModel | null {
  return data ? readForm(data.manifest, language) : null;
}

/** The content model in the tab's cache now, without asking the host: for warming a link on pointer or focus. */
export function cachedContentModel(): FormModel | null {
  if (source === null) return null;
  return modelOf(source.queries.getQueryData<AuthoringResult<"schema.get">>(["schema"]), source.language);
}

/** The tab's current content model, asking the host when ["schema"] is missing or stale. */
export async function activeContentModel(): Promise<FormModel | null> {
  const now = source;
  if (now === null) return null;
  const data = await now.queries.fetchQuery(contentModelQuery(now.api));
  return modelOf(data, now.language);
}
