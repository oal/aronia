import { createMemoryHistory, createRootRoute, createRoute, createRouter, Navigate, Outlet, parseSearchWith, redirect, retainSearchParams, stringifySearchWith, useRouterState, type RouterHistory } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { useEffect, useMemo, useRef, useState } from "react";
import { PageError } from "./components/PageError.js";
import { Loading } from "./components/Problem.js";
import { NotFound, Shell } from "./components/Shell.js";
import { parseExactly, searchAsText } from "./extensions/sections/search.js";
import { SectionLoading } from "./extensions/sections/SectionLoading.js";
import { sectionTitle } from "./components/sections.js";
import { readEditorSearch, type EditorSearch } from "./editor/search.js";
import { readPreviewSearch, type PreviewSearch } from "./editor/preview/address.js";
import { readCompareSearch, type CompareSearch } from "./pages/compare/search.js";
import { useI18n } from "./i18n/i18n.js";
import { lazyPage, PAGE_PENDING_MS, type PageLoads } from "./lazyPage.js";
import { readMissingSearch, readPagesSearch, readPeriod, readSearchesSearch, type MissingSearch, type PagesSearch, type PeriodSearch, type SearchesSearch } from "./model/statistics.js";
import type { FormModel } from "./model/form.js";
import { readInboxSearch, type InboxSearch } from "./model/forms.js";
import { ChangesetList, readFilters, type ChangesetFilters } from "./pages/ChangesetList.js";
import { readEventFilters, type EventFilters } from "./pages/system/eventFilters.js";
import { activeContentModel, cachedContentModel } from "./pages/content/activeModel.js";
import { ContentLayout, useContentModel, useSharedTypes, useSiteLocale } from "./pages/content/ContentLayout.js";
import { ContentTree, focusHeadingIn, readContentSearch, type ContentSearch } from "./pages/content/ContentTree.js";
import { readListSearch, type ListSearch } from "./pages/content/EntryList.js";
import { hasTree } from "./pages/content/rules.js";
import { Section } from "./pages/content/Section.js";
import { SitesOverview } from "./pages/content/SitesOverview.js";
import { TypeList } from "./pages/content/TypeList.js";
import { readAssetSearch, type AssetSearch } from "./pages/assets/search.js";
import { useApp, useSite, useWorkingIn } from "./app.js";
import { EmptyState, PageHeader } from "./components/ui.js";
import { Connections } from "./pages/Connections.js";
import { Passkeys } from "./pages/Passkeys.js";
import { readPeopleSearch, type PeopleSearch } from "./pages/peopleSearch.js";
import { SchemaPlan } from "./pages/SchemaPlan.js";
import { GeneralSettings, SettingsSection } from "./pages/Settings.js";
import { Start } from "./pages/Start.js";

/**
 * A route component that loads its pages before the router changes the page, and warms them on pointer or focus. The
 * router waits for `preload` until its pending limit, so a fast script never shows a loading state (and never hits
 * React Suspense's 300 ms fallback throttle); a slow one shows the pending component after PAGE_PENDING_MS.
 */
function loads(draw: () => ReactNode, ...pages: readonly PageLoads[]): (() => ReactNode) & PageLoads {
  const component = () => draw();
  return Object.assign(component, {
    preload: () => Promise.all(pages.map((page) => page.preload())).then(() => {}),
    warm: (params?: Record<string, string>) => pages.forEach((page) => page.warm(params)),
  });
}

function EditorLoading() {
  const { t } = useI18n();
  return <Loading label={t("common.loading")} />;
}

const root = createRootRoute({ component: Shell, notFoundComponent: NotFound });

/** Where signing in lands: the site's first page. */
const home = createRoute({ getParentRoute: () => root, path: "/", component: Start });

/** The list, its filters in the URL (`?show=review&state=…&kind=…`). */
const changesets = createRoute({
  getParentRoute: () => root,
  path: "/changesets",
  validateSearch: (search: Record<string, unknown>): ChangesetFilters => readFilters(search),
  component: function ChangesetsRoute() {
    return <ChangesetList filters={changesets.useSearch()} />;
  },
});

/** The changeset page loads when first opened (its own chunk). */
const ChangesetReview = lazyPage(() => import("./pages/ChangesetReview.js").then((m) => ({ default: m.ChangesetReview })));

/**
 * Reviewing a changeset: `?entry=&view=&site=&path=&locale=&device=&change=` what is shown of it, `?resume=<nonce>` back from
 * the step-up page, approve what this tab asked to approve (if the content is still that).
 */
const changeset = createRoute({
  getParentRoute: () => root,
  path: "/changesets/$id",
  validateSearch: (search: Record<string, unknown>): CompareSearch => readCompareSearch(search),
  component: loads(() => {
    const { id } = changeset.useParams();
    const search = changeset.useSearch();
    return <ChangesetReview key={id} id={id} search={search} />;
  }, ChangesetReview),
});

/** The Content section: its index beside the tree and the type lists. */
const content = createRoute({ getParentRoute: () => root, path: "/content", component: ContentLayout });

/** The page tree, `?deleted=1` for the deleted pages; under All sites, the sites to choose from (no site's tree). */
const contentTree = createRoute({
  getParentRoute: () => content,
  path: "/",
  validateSearch: (search: Record<string, unknown>): ContentSearch => readContentSearch(search),
  component: function ContentTreeRoute() {
    const { t } = useI18n();
    const { model } = useContentModel();
    const { site, allSites } = useSite();
    const locale = useSiteLocale();
    const search = contentTree.useSearch();
    const { changeset } = useWorkingIn();
    // Open on the sites to choose from: the tree that takes their place focuses its heading, once (a child's effect runs
    // before this one, which then clears the flag).
    const [opened, setOpened] = useState(false);
    useEffect(() => {
      if (opened && !allSites) setOpened(false);
    }, [opened, allSites]);
    // To another section, or its order, the path stays: the heading says which it is.
    const place = `${search.under ?? ""}|${search.order ? "order" : ""}`;
    const shownPlace = useRef(place);
    useEffect(() => {
      if (shownPlace.current === place) return;
      shownPlace.current = place;
      focusHeadingIn(document.getElementById("main"));
    }, [place]);
    if (!model || site === null) return null;
    if (allSites) return <SitesOverview onOpen={() => setOpened(true)} />;
    if (!hasTree(model)) {
      return (
        <>
          <PageHeader title={t("content.tree.title")} />
          <div className="card">
            <EmptyState icon="tree" title={t("content.tree.none")} />
          </div>
        </>
      );
    }
    if (search.under !== undefined && !search.order) {
      const { under, order: _order, ...filters } = search;
      return <Section key={`${under}|${changeset ?? ""}`} model={model} site={site} locale={locale} under={under} search={filters} />;
    }
    return <ContentTree model={model} site={site} locale={locale} search={search} focusHeading={opened} />;
  },
});

/** The model's redirects have a view of their own, which loads when first opened (it makes entries, with the entry picker). */
const RedirectsPage = lazyPage(() => import("./pages/content/Redirects.js").then((m) => ({ default: m.Redirects })), EditorLoading);

/** The type the router is opening (set by the route's beforeLoad, before its component is preloaded). */
let openingType: string | null = null;

/** Whether the type is known to open the redirects view. */
function opensRedirects(type: string | null, model: FormModel | null): boolean {
  return type !== null && model !== null && model.types.get(type)?.redirects === true;
}

function TypeListRoute() {
  const { type: key } = typeList.useParams();
  const search = typeList.useSearch();
  const { model } = useContentModel();
  const { site, allSites } = useSite();
  const shared = useSharedTypes();
  const { changeset } = useWorkingIn();
  const type = model?.types.get(key);
  if (!model) return null;
  if (!type || type.kind === "component") return <NotFound />;
  if (allSites && !shared.has(type.key)) return <Navigate to="/content" search={{}} replace />;
  if (type.redirects && site !== null) {
    return <RedirectsPage key={`${key}|${site}|${changeset ?? ""}`} model={model} type={type} site={site} search={search} />;
  }
  return <TypeList key={`${key}|${site ?? ""}|${changeset ?? ""}`} model={model} type={type} search={search} />;
}

/**
 * A type's entries, the filters and sort in the URL. Under All sites only a type whose entries may be shared lists (its
 * entries of every site and the shared ones); a link to a site's own type goes to the sites to choose from. A type's
 * redirects page is a script of its own, so the route loads and warms it too when the type has redirects.
 */
const typeList = createRoute({
  getParentRoute: () => content,
  path: "/types/$type",
  validateSearch: (search: Record<string, unknown>): ListSearch => readListSearch(search),
  beforeLoad: ({ params }) => {
    openingType = params.type;
  },
  component: Object.assign(TypeListRoute, {
    preload: async () => {
      const type = openingType;
      if (type === null) return;
      // The schema is what decides; when it can't be read, the page still opens and its own view handles the failure.
      const model = await activeContentModel().catch(() => null);
      if (opensRedirects(type, model)) await RedirectsPage.preload();
    },
    warm: (params?: Record<string, string>) => {
      const type = params?.["type"] ?? openingType;
      if (type === null) return;
      if (opensRedirects(type, cachedContentModel())) {
        RedirectsPage.warm();
        return;
      }
      // The cached model may be behind a change: read the active one in the background and warm then.
      void activeContentModel().then(
        (model) => {
          if (opensRedirects(type, model)) RedirectsPage.warm();
        },
        () => {},
      );
    },
  }),
});

/** The entry editor loads when first opened (its own chunk). */
const EntryEditorPage = lazyPage(() => import("./editor/EntryEditor.js").then((m) => ({ default: m.EntryEditorPage })));

/** `?locale=nb` the variant, `?changeset=…` the layer the form writes into, `?field=…` a field to focus. */
const entry = createRoute({
  getParentRoute: () => root,
  path: "/entries/$id",
  validateSearch: (search: Record<string, unknown>): EditorSearch => readEditorSearch(search),
  // The mode is kept from entry to entry; a link that names one goes to that.
  search: { middlewares: [retainSearchParams(["mode"])] },
  component: loads(() => {
    const { id } = entry.useParams();
    const search = entry.useSearch();
    return <EntryEditorPage id={id} search={search} />;
  }, EntryEditorPage),
});

/** A page by its address loads when first opened (its own chunk). */
const AddressPage = lazyPage(() => import("./pages/preview/AddressPage.js").then((m) => ({ default: m.AddressPage })));

/** A page by its address, `?site=&layer=&path=&locale=` (links to it are out there): its entry opens on the stage, and an address without one shows there. */
const preview = createRoute({
  getParentRoute: () => root,
  path: "/preview",
  validateSearch: (search: Record<string, unknown>): PreviewSearch => readPreviewSearch(search),
  component: loads(() => {
    const search = preview.useSearch();
    return <AddressPage search={search} />;
  }, AddressPage),
});

/** Where a changeset was compared on its pages before that was its review (links are out there): the review, at the same entry and view. */
const compare = createRoute({
  getParentRoute: () => root,
  path: "/changesets/$id/compare",
  validateSearch: (search: Record<string, unknown>): CompareSearch => readCompareSearch(search),
  beforeLoad: ({ params, search }) => {
    throw redirect({ to: "/changesets/$id", params, search, replace: true });
  },
});

/** The media library loads when first opened (its own chunk). */
const AssetLibraryPage = lazyPage(() => import("./pages/assets/AssetLibrary.js").then((m) => ({ default: m.AssetLibraryPage })));

/** The media library, its filters, search and view in the URL. */
const assets = createRoute({
  getParentRoute: () => root,
  path: "/assets",
  validateSearch: (search: Record<string, unknown>): AssetSearch => readAssetSearch(search),
  component: loads(() => {
    const search = assets.useSearch();
    const { changeset } = useWorkingIn();
    return <AssetLibraryPage key={changeset ?? ""} search={search} />;
  }, AssetLibraryPage),
});

/** The Forms section loads when first opened (its own chunks): the forms, a form's inbox, its spam and its recipients. */
const FormsListPage = lazyPage(() => import("./pages/forms/FormsList.js").then((m) => ({ default: m.FormsListPage })));
const FormLayout = lazyPage(() => import("./pages/forms/FormPage.js").then((m) => ({ default: m.FormLayout })));
const FormInboxTab = lazyPage(() => import("./pages/forms/FormPage.js").then((m) => ({ default: m.FormInboxTab })));
const FormSpamTab = lazyPage(() => import("./pages/forms/FormPage.js").then((m) => ({ default: m.FormSpamTab })));
const FormRecipientsTab = lazyPage(() => import("./pages/forms/FormPage.js").then((m) => ({ default: m.FormRecipientsTab })));

const forms = createRoute({ getParentRoute: () => root, path: "/forms", component: () => <Outlet /> });

const formsIndex = createRoute({
  getParentRoute: () => forms,
  path: "/",
  component: loads(() => <FormsListPage />, FormsListPage),
});

const form = createRoute({
  getParentRoute: () => forms,
  path: "/$form",
  component: loads(() => {
    const { form: formId } = form.useParams();
    return <FormLayout formId={formId} />;
  }, FormLayout),
});

const formInbox = createRoute({
  getParentRoute: () => form,
  path: "/",
  validateSearch: (search: Record<string, unknown>): InboxSearch => readInboxSearch(search),
  component: loads(() => {
    const { form: formId } = form.useParams();
    const search = formInbox.useSearch();
    return <FormInboxTab formId={formId} search={search} />;
  }, FormInboxTab),
});

const formSpam = createRoute({
  getParentRoute: () => form,
  path: "/spam",
  component: loads(() => {
    const { form: formId } = form.useParams();
    return <FormSpamTab formId={formId} />;
  }, FormSpamTab),
});

const formRecipients = createRoute({
  getParentRoute: () => form,
  path: "/recipients",
  component: loads(() => {
    const { form: formId } = form.useParams();
    return <FormRecipientsTab key={formId} formId={formId} />;
  }, FormRecipientsTab),
});

/** The Statistics section loads when first opened (its own chunk). Every tab keeps the period (`?days=`) in its address. */
const StatisticsLayout = lazyPage(() => import("./pages/statistics/Statistics.js").then((m) => ({ default: m.StatisticsLayout })));
const ToDoPage = lazyPage(() => import("./pages/statistics/ToDo.js").then((m) => ({ default: m.ToDoPage })));
const StatisticsPagesPage = lazyPage(() => import("./pages/statistics/Pages.js").then((m) => ({ default: m.StatisticsPagesPage })));
const StatisticsSearchesPage = lazyPage(() => import("./pages/statistics/Lists.js").then((m) => ({ default: m.StatisticsSearchesPage })));
const StatisticsMissingPage = lazyPage(() => import("./pages/statistics/Lists.js").then((m) => ({ default: m.StatisticsMissingPage })));
const StatisticsSourcesPage = lazyPage(() => import("./pages/statistics/Lists.js").then((m) => ({ default: m.StatisticsSourcesPage })));

const statistics = createRoute({ getParentRoute: () => root, path: "/statistics", component: loads(() => <StatisticsLayout />, StatisticsLayout) });

const statisticsToDo = createRoute({
  getParentRoute: () => statistics,
  path: "/",
  validateSearch: (search: Record<string, unknown>): PeriodSearch => readPeriod(search),
  component: loads(() => <ToDoPage />, ToDoPage),
});

/** `?filter=&sort=` the list, `?entry=&locale=` the page whose numbers are open. */
const statisticsPages = createRoute({
  getParentRoute: () => statistics,
  path: "/pages",
  validateSearch: (search: Record<string, unknown>): PagesSearch => readPagesSearch(search),
  component: loads(() => {
    const search = statisticsPages.useSearch();
    return <StatisticsPagesPage search={search} />;
  }, StatisticsPagesPage),
});

/** `?filter=` the list, `?term=` a search opened to what people chose. */
const statisticsSearches = createRoute({
  getParentRoute: () => statistics,
  path: "/searches",
  validateSearch: (search: Record<string, unknown>): SearchesSearch => readSearchesSearch(search),
  component: loads(() => {
    const search = statisticsSearches.useSearch();
    return <StatisticsSearchesPage search={search} />;
  }, StatisticsSearchesPage),
});

/** `?by=bots` what bots asked for, never in one list with people's. */
const statisticsMissing = createRoute({
  getParentRoute: () => statistics,
  path: "/missing",
  validateSearch: (search: Record<string, unknown>): MissingSearch => readMissingSearch(search),
  component: loads(() => {
    const search = statisticsMissing.useSearch();
    return <StatisticsMissingPage search={search} />;
  }, StatisticsMissingPage),
});

const statisticsSources = createRoute({
  getParentRoute: () => statistics,
  path: "/sources",
  validateSearch: (search: Record<string, unknown>): PeriodSearch => readPeriod(search),
  component: loads(() => {
    const search = statisticsSources.useSearch();
    return <StatisticsSourcesPage search={search} />;
  }, StatisticsSourcesPage),
});

/** The People section loads when first opened (its own chunk). */
const PeopleSection = lazyPage(() => import("./pages/People.js").then((m) => ({ default: m.PeopleSection })));
const PeopleList = lazyPage(() => import("./pages/People.js").then((m) => ({ default: m.PeopleList })));
const PersonPage = lazyPage(() => import("./pages/People.js").then((m) => ({ default: m.PersonPage })));

/** `?resume=<nonce>`: back from the step-up page, open the form this tab left, filled in as it was. */
const people = createRoute({
  getParentRoute: () => root,
  path: "/people",
  component: loads(() => {
    const resume = useRouterState({ select: (s) => readPeopleSearch(s.location.search as Record<string, unknown>).resume });
    return <PeopleSection resume={resume ?? null} />;
  }, PeopleSection),
});

/** The list, its filters in the address (`?q=&state=`). */
const peopleList = createRoute({
  getParentRoute: () => people,
  path: "/",
  validateSearch: (search: Record<string, unknown>): PeopleSearch => readPeopleSearch(search),
  component: loads(() => {
    const search = peopleList.useSearch();
    return <PeopleList search={search} />;
  }, PeopleList),
});

/** Everyone's connected apps, a page of their own beside the people. */
const peopleConnections = createRoute({ getParentRoute: () => people, path: "/connections", component: () => <Connections everyone /> });

const person = createRoute({
  getParentRoute: () => people,
  path: "/$id",
  component: loads(() => {
    const { id } = person.useParams();
    return <PersonPage key={id} id={id} />;
  }, PersonPage),
});

/** `?resume=<nonce>`: back from the step-up page, approve the plan this tab asked to approve. */
const schemaPlan = createRoute({
  getParentRoute: () => root,
  path: "/schema/plans/$hash",
  validateSearch: (search: Record<string, unknown>): { resume?: string } => (typeof search["resume"] === "string" ? { resume: search["resume"] } : {}),
  component: function SchemaPlanRoute() {
    const { hash } = schemaPlan.useParams();
    return <SchemaPlan key={hash} hash={hash} resume={schemaPlan.useSearch().resume ?? null} />;
  },
});

/** The System section loads when first opened (its own chunk). */
const SystemSection = lazyPage(() => import("./pages/system/System.js").then((m) => ({ default: m.SystemSection })));
const SystemIndex = lazyPage(() => import("./pages/system/System.js").then((m) => ({ default: m.SystemIndex })));
const WebhooksPage = lazyPage(() => import("./pages/system/Webhooks.js").then((m) => ({ default: m.WebhooksPage })));
const WebhookPage = lazyPage(() => import("./pages/system/Webhooks.js").then((m) => ({ default: m.WebhookPage })));
const JobsPage = lazyPage(() => import("./pages/system/Jobs.js").then((m) => ({ default: m.JobsPage })));
const JobPage = lazyPage(() => import("./pages/system/Jobs.js").then((m) => ({ default: m.JobPage })));
const HandlersPage = lazyPage(() => import("./pages/system/Handlers.js").then((m) => ({ default: m.HandlersPage })));
const SiteSettings = lazyPage(() => import("./pages/SiteSettings.js").then((m) => ({ default: m.SiteSettings })));
const EventsLogPage = lazyPage(() => import("./pages/system/Events.js").then((m) => ({ default: m.EventsPage })));

const system = createRoute({
  getParentRoute: () => root,
  path: "/system",
  component: loads(() => <SystemSection />, SystemSection),
});

const systemIndex = createRoute({ getParentRoute: () => system, path: "/", component: loads(() => <SystemIndex />, SystemIndex) });

const webhooks = createRoute({ getParentRoute: () => system, path: "/webhooks", component: loads(() => <WebhooksPage />, WebhooksPage) });

const webhook = createRoute({
  getParentRoute: () => system,
  path: "/webhooks/$id",
  component: loads(() => {
    const { id } = webhook.useParams();
    return <WebhookPage id={id} />;
  }, WebhookPage),
});

/** `?resume=<nonce>`: back from the step-up page, run the destructive job this tab asked to run. */
const jobs = createRoute({
  getParentRoute: () => system,
  path: "/jobs",
  validateSearch: (search: Record<string, unknown>): { resume?: string } => (typeof search["resume"] === "string" ? { resume: search["resume"] } : {}),
  component: loads(() => {
    const { resume } = jobs.useSearch();
    return <JobsPage resume={resume ?? null} />;
  }, JobsPage),
});

const job = createRoute({
  getParentRoute: () => system,
  path: "/jobs/$name",
  component: loads(() => {
    const { name } = job.useParams();
    return <JobPage name={name} />;
  }, JobPage),
});

const handlers = createRoute({ getParentRoute: () => system, path: "/handlers", component: loads(() => <HandlersPage />, HandlersPage) });

const events = createRoute({
  getParentRoute: () => system,
  path: "/events",
  validateSearch: (search: Record<string, unknown>): EventFilters => readEventFilters(search),
  component: loads(() => {
    const filters = events.useSearch();
    return <EventsLogPage filters={filters} />;
  }, EventsLogPage),
});

/** The sites as the host has them, for everybody: it asks for no permission. */
const systemSites = createRoute({ getParentRoute: () => system, path: "/sites", component: loads(() => <SiteSettings />, SiteSettings) });

/** The section host loads when first opened (its own chunk), and its loading page has the section's title and focus. */
const SectionPage = lazyPage(() => import("./extensions/sections/SectionHost.js").then((m) => ({ default: m.SectionPage })), SectionPending);

/**
 * One route for every section an admin extension adds (ADR 0047): `/$section/$`.
 * The extension's name is the first segment, the rest of the address is its own path, and the admin's own routes win.
 * It has no `preload`: the router would stay pending, and the shell would move the focus to the title only once the
 * script is there, away from where the person had put it meanwhile.
 */
const extensionSection = createRoute({
  getParentRoute: () => root,
  path: "/$section/$",
  pendingComponent: SectionPending,
  component: Object.assign(() => {
    const { section: name, _splat } = extensionSection.useParams();
    const search = extensionSection.useSearch();
    const text = useMemo(() => searchAsText(search), [search]);
    return <SectionPage name={name} splat={_splat} search={text} />;
  }, { warm: SectionPage.warm }),
});

/** The section's title while its script loads, from the address the route matched. */
function SectionPending(): ReactNode {
  const { section: name } = extensionSection.useParams();
  const { config } = useApp();
  const { lang } = useI18n();
  const section = config.extensions.find((entry) => entry.name === name)?.section;
  return section === undefined ? null : <SectionLoading title={sectionTitle(section, lang, name)} />;
}

const settings = createRoute({ getParentRoute: () => root, path: "/settings", component: SettingsSection });

const general = createRoute({ getParentRoute: () => settings, path: "/", component: GeneralSettings });

/** `?resume=<nonce>`: back from the step-up page, open what this tab was adding or removing. */
const passkeys = createRoute({
  getParentRoute: () => settings,
  path: "/passkeys",
  validateSearch: (search: Record<string, unknown>): { resume?: string } => (typeof search["resume"] === "string" ? { resume: search["resume"] } : {}),
  component: function PasskeysRoute() {
    return <Passkeys resume={passkeys.useSearch().resume ?? null} />;
  },
});

const connections = createRoute({ getParentRoute: () => settings, path: "/connections", component: Connections });

/** Where the sites were before they were in System (links are out there). */
const siteSettings = createRoute({
  getParentRoute: () => settings,
  path: "/sites",
  beforeLoad: () => {
    throw redirect({ to: "/system/sites", replace: true });
  },
});

const routeTree = root.addChildren([home, content.addChildren([contentTree, typeList]), assets, changesets, changeset, compare, entry, preview, forms.addChildren([formsIndex, form.addChildren([formInbox, formSpam, formRecipients])]), statistics.addChildren([statisticsToDo, statisticsPages, statisticsSearches, statisticsMissing, statisticsSources]), people.addChildren([peopleList, peopleConnections, person]), system.addChildren([systemIndex, webhooks, webhook, jobs, job, handlers, events, systemSites]), schemaPlan, extensionSection, settings.addChildren([general, passkeys, connections, siteSettings])]);

/** The admin's router under /admin (a test passes a memory history). */
export function createAdminRouter(history?: RouterHistory) {
  return createRouter({
    routeTree,
    basepath: "/admin",
    parseSearch: parseSearchWith(parseExactly),
    stringifySearch: stringifySearchWith(JSON.stringify, parseExactly),
    ...(history ? { history } : {}),
    defaultPreload: false,
    defaultPendingComponent: EditorLoading,
    defaultPendingMs: PAGE_PENDING_MS,
    defaultPendingMinMs: 0,
    defaultErrorComponent: PageError,
  });
}

export function memoryRouter(path: string) {
  return createAdminRouter(createMemoryHistory({ initialEntries: [path] }));
}

declare module "@tanstack/react-router" {
  interface Register {
    router: ReturnType<typeof createAdminRouter>;
  }
}
