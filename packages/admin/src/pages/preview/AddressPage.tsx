// A page by its address (`/admin/preview?site=&layer=&path=&locale=`, docs/spec/13-admin.md#preview): the path is resolved in
// the layer's stack (the Query API with a preview token) and its entry opens on the stage, to go around the site from, in the
// same language and layer. An address that has no entry (a search page, a page the site makes itself) shows here, on a stage of
// its own: the bar says it is no entry, and a link to a page that has one leads there. Holds no rule: what the token may show,
// and what the site renders, are the core's and the site's.
import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import type { PreviewPlace } from "../../api.js";
import { mayRun, useAccess, useApp, usePreviewTemplate, useSite, useWorkingIn } from "../../app.js";
import { useAssistantPage } from "../../assistant/AssistantProvider.js";
import { usePointing } from "../../assistant/pointing.js";
import { BarSlot, useBreadcrumbs } from "../../components/frame.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { EmptyState } from "../../components/ui.js";
import { layerOf, previewSearch, type PreviewSearch } from "../../editor/preview/address.js";
import { usePreviewFrame } from "../../editor/preview/frame.js";
import { PreviewChannel, previewOrigin, type FocusRequest } from "../../editor/preview/link.js";
import { NoEntryHere } from "../../editor/preview/NoEntryHere.js";
import { PreviewStage, usePageWidth } from "../../editor/preview/PreviewPane.js";
import { ViewMenu } from "../../editor/preview/ViewMenu.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { siteLabel } from "../../model/site.js";
import { useAutoNavigate } from "../../navigation.js";

export function AddressPage({ search }: { search: PreviewSearch }) {
  const { t, lang } = useI18n();
  const access = useAccess();
  const { sites, ready } = useSite();
  // The site's preview address (a host per locale: the locale's); a site without one has nothing to show, and says so.
  const template = usePreviewTemplate(search.site ?? null, search.locale ?? null);
  useDocumentTitle(t("preview.title"));
  const known = search.site ? sites.find((s) => s.id === search.site) : undefined;
  if (known && !template) {
    const site = siteLabel(known, lang);
    return (
      <Nothing title={t("preview.address.noPreview.title", { site })}>
        <p data-testid="address-no-preview">{t("preview.address.noPreview.text", { site, key: `Aronia:Sites:${known.id}:PreviewUrl` })}</p>
      </Nothing>
    );
  }
  if (search.site && (access.isPending || !ready)) return <Loading label={t("common.loading")} />;
  if (!search.site || !template || previewOrigin(template) === null || !mayRun(access.data, "preview.createToken")) {
    return (
      <Nothing title={t("preview.address.noSite.title")}>
        <p>{t("preview.address.noSite.text")}</p>
      </Nothing>
    );
  }
  return <Address key={`${search.site}|${search.layer ?? ""}`} site={search.site} template={template} search={search} />;
}

function Nothing({ title, children }: { title: string; children: ReactNode }) {
  const { t } = useI18n();
  return (
    <div className="address-nothing" data-testid="address-nothing">
      <h1 className="visually-hidden">{title}</h1>
      <EmptyState icon="preview" title={title}>
        {children}
        <p>
          <Link to="/">{t("notFound.home")}</Link>
        </p>
      </EmptyState>
    </div>
  );
}

function Address({ site, template, search }: { site: string; template: string; search: PreviewSearch }) {
  const { t } = useI18n();
  const { resolvePreview } = useApp();
  const { sites } = useSite();
  const { follow } = useWorkingIn();
  const autoNavigate = useAutoNavigate();
  const changeset = layerOf(search);
  const path = search.path ?? "/";
  const locale = search.locale ?? null;
  const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? locale : null;
  const channel = useMemo(() => new PreviewChannel(), []);

  /** The page's entry on the stage, in this layer: for the shared drafts the tab leaves the changeset it works in. */
  const open = (place: PreviewPlace, replace: boolean) => {
    if (changeset === null) follow(null);
    const at = place.locale ?? locale;
    void autoNavigate({ to: "/entries/$id", params: { id: place.entry }, search: { ...(at ? { locale: at } : {}), ...(changeset ? { changeset } : {}), mode: "browse" }, replace });
  };
  const pointRef = useRef<(focus: FocusRequest | null) => void>(() => undefined);
  const frame = usePreviewFrame({
    channel,
    template,
    site,
    changeset,
    linkLocale,
    start: path,
    // Nothing here is this page's to edit.
    onFocus: () => undefined,
    onFollow: (place) => open(place, false),
    onNowhere: (at) => void autoNavigate({ to: "/preview", search: previewSearch({ site, changeset, path: at, locale }), replace: true }),
    onPoint: (focus) => pointRef.current(focus),
  });
  const { token, secret, src, ready, showing } = frame;
  pointRef.current = usePointing({ channel, ready, showing, changeset });
  // The page's links lead on, and nothing in it opens a field.
  useEffect(() => channel.browse(true), [channel]);

  const place = useQuery({
    queryKey: ["preview-address", site, changeset, path, linkLocale],
    enabled: secret !== null,
    retry: false,
    gcTime: 0,
    queryFn: async () => ({ found: await resolvePreview(site, path, secret!, linkLocale) }),
  });
  const found = place.data?.found ?? null;
  const openRef = useRef(open);
  openRef.current = open;
  useEffect(() => {
    if (found !== null) openRef.current(found, true);
  }, [found]);
  // Drawn once the address is known to have no entry, then kept while the person goes on from it.
  const [drawn, setDrawn] = useState(false);
  if (place.data && found === null && !drawn) setDrawn(true);

  const at = showing ?? path;
  useAssistantPage(site, drawn ? at : null, locale, changeset);
  useBreadcrumbs([{ label: at }]);
  const { fit, ...width } = usePageWidth(drawn ? src : null);
  const heading = t("preview.frameTitle", { title: at });
  const problem = token.error ?? place.error;
  return (
    <div className="editor" data-stage="page" data-testid="address-stage">
      <h1 className="visually-hidden">{heading}</h1>
      <div className="editor-main">
        <div className="editor-stage">
          <div className="editor-canvas">
            <section className="preview-pane" aria-label={t("preview.title")}>
              {problem ? (
                <div className="preview-state">
                  <ProblemNotice error={problem} />
                  <p>
                    <Link to="/">{t("notFound.home")}</Link>
                  </p>
                </div>
              ) : drawn && src ? (
                <PreviewStage className={`preview-stage preview-stage-${width.device}`} fit={fit} device={width.device} src={src} nonce={frame.nonce} frameRef={frame.frameRef} title={heading} ready={ready} showing={showing} />
              ) : (
                <p className="preview-state muted">{t("preview.loading")}</p>
              )}
            </section>
          </div>
        </div>
      </div>
      {drawn && !problem ? (
        <>
          <BarSlot place="modes">
            <ViewMenu {...width} onReload={src ? frame.reload : null} onOpenTab={src && secret ? frame.openInTab : null} />
          </BarSlot>
          <BarSlot place="state">
            <NoEntryHere />
          </BarSlot>
        </>
      ) : null}
    </div>
  );
}
