// Making a redirect entry: an ordinary entry of the model's redirect type (docs/spec/03-content-model.md#redirects), drafted
// where the person's edits go. The core checks it as it checks any other; its refusal and warnings are given as they come.
import { useQueryClient } from "@tanstack/react-query";
import { useRef, useState } from "react";
import type { JsonValue } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp, useWorkingIn } from "../../app.js";
import { checkAddress, isFullUrl, pathOfAddress } from "../../model/redirects.js";
import { useLayerFor, useLayerShown } from "../../components/WorkingIn.js";
import { refreshAfterChange } from "../../components/refresh.js";
import type { TypeDef } from "../../model/form.js";

/** The redirect made, and the changeset it went into. */
export type CreatedRedirect = AuthoringResult<"entries.create"> & { changeset: string | null };

/** Where a redirect leads: a page, which it follows when that moves, or an address as it is written. */
export type RedirectTarget = { id: string; type: string } | { href: string };

export interface NewRedirect {
  /** The address as typed: a path, or a full URL on the site. */
  from: string;
  /** Where it leads; left out for status 410 (gone). */
  to?: RedirectTarget | undefined;
  /** 301 when left out. */
  status?: number | undefined;
  /** The locale the address is in; needed only where paths don't say it (a host per locale). */
  fromLocale?: string | null | undefined;
}

export function useCreateRedirect(type: TypeDef | null, site: string) {
  const { api } = useApp();
  const client = useQueryClient();
  const { changeset: working } = useWorkingIn();
  const shown = useLayerShown()(working, null);
  const layerFor = useLayerFor();
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  // The same attempt sent again (an answer lost on the way) makes no second redirect.
  const attempt = useRef<{ key: string; input: string } | null>(null);
  const create = async ({ from, to, status, fromLocale }: NewRedirect): Promise<CreatedRedirect | null> => {
    if (!type) return null;
    setBusy(true);
    setError(null);
    try {
      return await send({ from: pathOfAddress(from), to, status, fromLocale: isFullUrl(from) ? await localeOf(from, fromLocale) : fromLocale });
    } catch (err) {
      setError(err);
      return null;
    } finally {
      setBusy(false);
    }
  };
  // Whose address a URL is, is the core's to say: it refuses one of another site, and with a host per locale the host says the locale.
  const localeOf = async (url: string, chosen: string | null | undefined): Promise<string | null | undefined> => {
    const { steps } = await checkAddress(api, { site, address: url.trim() }, chosen);
    return chosen ? (steps.find((step) => step.redirect?.origin !== "alias")?.locale ?? chosen) : chosen;
  };
  const send = async ({ from, to, status, fromLocale }: NewRedirect): Promise<CreatedRedirect> => {
    if (!type) throw new Error("no redirect type");
    const fields: Record<string, JsonValue> = {
      from,
      ...(to ? { to: "href" in to ? { kind: "external", href: to.href } : { kind: "internal", ref: { id: to.id, type: to.type }, anchor: null, query: null } } : {}),
      ...(status !== undefined && status !== 301 ? { status } : {}),
      ...(fromLocale ? { fromLocale } : {}),
    };
    const changeset = await layerFor(working, null);
    const input = { type: type.key, site, ...(changeset ? { changeset } : { target: "shared" }), fields };
    const signature = JSON.stringify(input);
    if (attempt.current?.input !== signature) attempt.current = { key: crypto.randomUUID(), input: signature };
    const made = await api.call("entries.create", input, { idempotencyKey: attempt.current.key });
    attempt.current = null;
    void refreshAfterChange(client, changeset);
    return { ...made, changeset };
  };
  return { create, error, busy, changeset: shown };
}
