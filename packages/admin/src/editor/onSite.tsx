// Whether a text is as it is on the site, beside its tools. What is published is read once for the open entry, and compared here
// as the person types.
import { useQuery } from "@tanstack/react-query";
import { createContext, useContext, useMemo, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { useApp } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { isObject } from "../model/diff.js";
import type { TypeDef } from "../model/form.js";
import { getAt, same, topOf, type Shape } from "../model/patch.js";
import { useMediaQuery } from "./preview/layout.js";
import type { EditorTarget, Sys } from "./session.js";

type Published = (path: string) => { value: JsonValue | undefined } | null;
const PublishedContext = createContext<Published | null>(null);

/** Gives the texts inside it what is published, while `on` (their tools are in the strip) and where there is room to say so. */
export function PublishedValues({ on, target, sys, type, shape, children }: { on: boolean; target: EditorTarget; sys: Sys; type: TypeDef; shape: Shape | undefined; children: ReactNode }) {
  const { api } = useApp();
  const room = useMediaQuery("(min-width: 1100px)");
  const version = sys.version ?? null;
  const read = useQuery({
    queryKey: ["published", target.entry, target.locale, version],
    enabled: on && room && version !== null,
    queryFn: () => api.call("entries.get", { entry: `${target.entry}@${version}`, locale: target.locale }),
    staleTime: Number.POSITIVE_INFINITY,
    retry: false,
  });
  const fields = on && room ? read.data?.fields : undefined;
  const published = useMemo((): Published | null => {
    if (!isObject(fields)) return null;
    // The version is the language's own: a field all languages share may have been published since.
    const own = new Set(type.fields.filter((f) => f.localized || !type.localized).map((f) => f.key));
    return (path) => (own.has(topOf(path)) ? { value: getAt(fields, path, shape) } : null);
  }, [fields, type, shape]);
  return <PublishedContext.Provider value={published}>{children}</PublishedContext.Provider>;
}

export function OnSite({ path, value }: { path: string; value: JsonValue | undefined }) {
  const { t } = useI18n();
  const published = useContext(PublishedContext)?.(path) ?? null;
  const as = useMemo(() => (published === null ? null : same(published.value, value)), [published?.value, published === null, value]);
  if (as === null) return null;
  return (
    <span className="tools-on-site" data-testid="on-site" data-same={as}>
      {t(as ? "tools.same" : "tools.changed")}
    </span>
  );
}
