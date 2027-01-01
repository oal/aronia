// What every story sits in: the admin's stylesheet, the theme forced through <html data-theme> (the tokens' switch;
// prefers-color-scheme otherwise), and the admin's providers (services against the fake host, queries, the language,
// the site and where edits go). The toolbar switches the language (en/nb) and the theme. A story that needs the
// Authoring API gives its answers as `parameters.fakeHost` (a Handler, as the tests write them; testing/fixtures.ts has
// the library's), and one that works in a changeset names it as `parameters.workingIn` (the tab's choice, which the
// admin reads from sessionStorage when it starts), and the site switcher's choice as `parameters.site` (`*`: All sites).
// `parameters.previewSite: true` gives the editor a preview route: the static sample page under public/preview-site, whose
// overlay is taken to compare (it says nothing itself), or with `parameters.previewSupport: "older"` to be an older one.
// `parameters.thumbnails` are the media types besides images the host makes thumbnails of.
// `parameters.assistant` is `aronia-config`'s assistant (the host has it on).
// `parameters.extensions` are `aronia-config`'s admin extensions (the host registered them).
// `parameters.favicons` gives sites' favicons by origin (a data: URL each; testing/fixtures.ts has some): without it every
// site shows its letters, and no story fetches a site's favicon from the network.
import type { Decorator, Preview } from "@storybook/react-vite";
import { useState, type ReactNode } from "react";
import { isUiLanguage, type UiLanguage } from "../src/i18n/i18n.js";
import type { AdminExtensionConfig } from "../src/config.js";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type Handler, type RenderOptions } from "../testing/fakeHost.js";
import type { AssistantConfig } from "../src/assistant/wire.js";
import { PREVIEW_SUPPORT, supportKey, type FrameSupport } from "../src/editor/preview/support.js";
import "../src/styles.css";
import "./preview.css";

export type Theme = "light" | "dark";

const WORKING_KEY = "aronia:working-in";
/** The site switcher's choice in the tab (`*`: All sites); `parameters.site` sets it, else the tab hasn't chosen. */
const SITE_KEY = "aronia:site";

/**
 * The sample site's page (public/preview-site, a static library page) as the preview route a story's editor frames:
 * served beside the stories, so same-origin, with the token in the fragment as a real route has it.
 */
function previewSiteUrl(): string {
  const here = window.location.href.split(/[?#]/)[0] ?? "";
  return `${here.replace(/[^/]*$/, "")}preview-site/index.html?path=/#token={token}`;
}

function StoryAdmin({
  language,
  handler,
  workingIn,
  site,
  previewUrl,
  previewSupport,
  assistant,
  favicons,
  thumbnails,
  extensions,
  children,
}: {
  language: UiLanguage;
  handler: Handler;
  workingIn: string | null;
  site: string | null;
  previewUrl: string | null;
  previewSupport: FrameSupport;
  assistant: AssistantConfig | null;
  favicons: RenderOptions["favicons"];
  thumbnails: readonly string[];
  extensions: readonly AdminExtensionConfig[];
  children: ReactNode;
}) {
  const [admin] = useState(() => {
    // The sample page says nothing of its overlay: what it would say is the story's.
    PREVIEW_SUPPORT.clear();
    if (previewUrl !== null) PREVIEW_SUPPORT.set(supportKey(previewUrl, "main"), previewSupport);
    try {
      if (workingIn) sessionStorage.setItem(WORKING_KEY, workingIn);
      else sessionStorage.removeItem(WORKING_KEY);
      if (site) sessionStorage.setItem(SITE_KEY, site);
      else sessionStorage.removeItem(SITE_KEY);
    } catch {
      // Without storage the story shows the shared draft.
    }
    return { services: servicesFor(fakeHost(handler), { browserLanguages: [language], previewUrl, assistant, thumbnails, extensions, ...(favicons ? { favicons } : {}) }), queries: testQueryClient() };
  });
  return (
    <FakeAdmin services={admin.services} queries={admin.queries}>
      {children}
    </FakeAdmin>
  );
}

const noAnswers: Handler = () => undefined;

const withTheme: Decorator = (Story, context) => {
  const theme: Theme = context.globals["theme"] === "dark" ? "dark" : "light";
  document.documentElement.dataset["theme"] = theme;
  return <Story />;
};

const withAdmin: Decorator = (Story, context) => {
  const locale: unknown = context.globals["locale"];
  const language: UiLanguage = isUiLanguage(locale) ? locale : "en";
  const handler = (context.parameters["fakeHost"] as Handler | undefined) ?? noAnswers;
  const workingIn = typeof context.parameters["workingIn"] === "string" ? context.parameters["workingIn"] : null;
  const site = typeof context.parameters["site"] === "string" ? context.parameters["site"] : null;
  const previewUrl = context.parameters["previewSite"] === true ? previewSiteUrl() : null;
  const assistant = (context.parameters["assistant"] as AssistantConfig | undefined) ?? null;
  const previewSupport: FrameSupport = context.parameters["previewSupport"] === "older" ? "older" : "compares";
  const favicons = context.parameters["favicons"] as RenderOptions["favicons"];
  const thumbnails = (context.parameters["thumbnails"] as readonly string[] | undefined) ?? [];
  const extensions = (context.parameters["extensions"] as readonly AdminExtensionConfig[] | undefined) ?? [];
  return (
    <StoryAdmin
      key={`${language}|${context.id}`}
      language={language}
      handler={handler}
      workingIn={workingIn}
      site={site}
      previewUrl={previewUrl}
      previewSupport={previewSupport}
      assistant={assistant}
      favicons={favicons}
      thumbnails={thumbnails}
      extensions={extensions}
    >
      <Story />
    </StoryAdmin>
  );
};

const preview: Preview = {
  globalTypes: {
    locale: {
      description: "The admin's language",
      toolbar: {
        title: "Language",
        icon: "globe",
        items: [
          { value: "en", title: "English" },
          { value: "nb", title: "Norsk bokmål" },
          { value: "da", title: "Dansk" },
          { value: "sv", title: "Svenska" },
          { value: "de", title: "Deutsch" },
          { value: "fr", title: "Français" },
        ],
        dynamicTitle: true,
      },
    },
    theme: {
      description: "Light or dark",
      toolbar: {
        title: "Theme",
        icon: "mirror",
        items: [
          { value: "light", title: "Light", icon: "sun" },
          { value: "dark", title: "Dark", icon: "moon" },
        ],
        dynamicTitle: true,
      },
    },
  },
  initialGlobals: { locale: "en", theme: "light" },
  decorators: [withAdmin, withTheme],
  parameters: {
    layout: "padded",
    controls: { expanded: true },
    a11y: { test: "error" },
  },
  tags: ["autodocs"],
};

export default preview;
