// The Forms section (docs/spec/13-admin.md#forms): one component draws every page from the address after the
// section's name. The form page stays mounted between its inbox, spam and recipients tabs. The section has its own
// React Query client, made when it opens and emptied when it closes.
import { QueryClientProvider } from "@tanstack/react-query";
import { useEffect, useState, type ReactNode } from "react";
import { NotFound, type SectionProps } from "@aronia-cms/admin-extensions";
import { readInboxSearch } from "../../model/forms.js";
import { FormInboxTab, FormLayout, FormRecipientsTab, FormSpamTab } from "./FormPage.js";
import { FormsListPage } from "./FormsList.js";
import { createFormsQueryClient, setActiveFormsQueryClient } from "./queryClient.js";

function pageFor(path: readonly string[], search: Readonly<Record<string, string>>): ReactNode {
  if (path.length === 0) return <FormsListPage />;
  const [formId, tab, ...rest] = path;
  if (formId === undefined || rest.length > 0) return <NotFound />;
  if (tab === undefined) {
    return (
      <FormLayout formId={formId}>
        <FormInboxTab formId={formId} search={readInboxSearch(search)} />
      </FormLayout>
    );
  }
  if (tab === "spam") {
    return (
      <FormLayout formId={formId}>
        <FormSpamTab formId={formId} />
      </FormLayout>
    );
  }
  if (tab === "recipients") {
    return (
      <FormLayout formId={formId}>
        <FormRecipientsTab key={formId} formId={formId} />
      </FormLayout>
    );
  }
  return <NotFound />;
}

export function FormsSection({ path, search }: SectionProps) {
  const [client] = useState(createFormsQueryClient);
  useEffect(() => {
    setActiveFormsQueryClient(client);
    return () => {
      setActiveFormsQueryClient(null);
      client.clear();
    };
  }, [client]);
  return <QueryClientProvider client={client}>{pageFor(path, search)}</QueryClientProvider>;
}
