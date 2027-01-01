// The Forms section's own React Query client: made when the section opens and emptied when it closes, so strangers'
// answers don't stay in memory after sign-out. It keeps the admin's refresh habits and doesn't retry a signed-out call.
import { QueryClient } from "@tanstack/react-query";
import { isSignInRequired } from "@aronia-cms/admin-extensions";

/** The client a Forms section makes for itself. */
export function createFormsQueryClient(): QueryClient {
  return new QueryClient({
    defaultOptions: {
      queries: {
        staleTime: 0,
        refetchOnWindowFocus: true,
        retry: (failureCount, error) => !isSignInRequired(error) && failureCount < 1,
      },
    },
  });
}
