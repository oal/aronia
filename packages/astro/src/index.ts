// @aronia-cms/astro (docs/spec/07-frontend.md#per-framework): wiring only; behaviour lives in the framework-free packages.
// Components are .astro files: @aronia-cms/astro/RichText.astro, ComponentList.astro, ComponentItem.astro, Image.astro,
// PageTemplate.astro, AroniaPreview.astro, AroniaStatistics.astro, SearchStatistics.astro and SeoHead.astro. The content layer loader is @aronia-cms/astro/loader.

export { aroniaMiddleware } from "./middleware.js";
export type { AroniaMiddlewareOptions, FormsMiddlewareOptions } from "./middleware.js";
export { aroniaOf, pageOf } from "./locals.js";
export type { AroniaLocals } from "./locals.js";
export { resolvePage } from "./page.js";
export type { PageContext, PageResult, ResolvedPage } from "./page.js";
export { defineShell, readShell } from "./shell.js";
export type { Shell, ShellContext, ShellQueries } from "./shell.js";
export { defineTemplates, pageHead, templateFor } from "./templates.js";
export type { PageHead, Template, TemplateHead, TemplateProps, Templates } from "./templates.js";
export { seoHead } from "./seo.js";
export type { AroniaHead, AroniaHeadImage } from "./seo.js";
export { defineRichTextComponentView, richTextComponentJsonLd, richTextSegments } from "./richtext.js";
export type { RichTextComponent, RichTextComponentJsonLd, RichTextComponentProps, RichTextComponents, RichTextNodes, RichTextSegment } from "./richtext.js";
export { editableFor } from "./editable.js";
export type { Editable } from "./editable.js";
export { componentJsonLd, defineComponentView, viewOf } from "./components.js";
export type { ComponentJsonLd, ComponentJsonLdRegistry, ComponentView, ComponentViewExtras, ComponentViews } from "./components.js";
export type { ComponentViewProps, Edit } from "@aronia-cms/preview";
export { createTagCache, pictureOf } from "@aronia-cms/client";
export { RestrictedError, isRestrictedError } from "@aronia-cms/client";
export { bypassesPageCacheForForm, currentFormPost, formStateOf } from "@aronia-cms/forms/server";
export type { FormContext, FormPost, FormState } from "@aronia-cms/forms";
export type { TagCache, Visitor } from "@aronia-cms/client";
export type { PreviewSession } from "@aronia-cms/preview";
export { stegaClean, stegaDecode, stegaEncode, stegaSplit } from "@aronia-cms/preview";
export type { StegaSegment } from "@aronia-cms/preview";
