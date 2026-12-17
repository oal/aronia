import { ComponentList, type ComponentViewProps } from "@aronia-cms/tanstack-start";
import type { Article, Hero, Quote } from "../aronia.gen";

/**
 * Renders an article's sections, each by the view for its type: a component type added to the model without one here is a
 * type error. In preview each view's `edit` makes its fields editable regions, wherever the component is.
 */
export function Sections({ entry }: { entry: Article }) {
  const { sections } = entry.fields;
  if (sections.length === 0) return null;
  return (
    <div className="sections">
      <ComponentList items={sections} of={entry} field="sections" components={{ hero: HeroSection, quote: QuoteSection }} />
    </div>
  );
}

function QuoteSection({ fields, edit }: ComponentViewProps<Quote>) {
  return (
    <blockquote className="quote">
      <p {...edit("text")}>{fields.text}</p>
      {fields.attribution !== null && <footer {...edit("attribution")}>{fields.attribution}</footer>}
    </blockquote>
  );
}

function HeroSection({ fields, edit }: ComponentViewProps<Hero>) {
  const { headline, text, callToAction } = fields;
  // A link to an entry that isn't live here has no URL; it renders as plain text.
  const href = callToAction?.url ?? null;
  return (
    <section className="hero">
      <h2 {...edit("headline")}>{headline}</h2>
      {text !== null && <p {...edit("text")}>{text}</p>}
      {/* The banner has no label for its link: an internal link reads as the page's title, an external one as its address. */}
      {href !== null && (
        <a className="button" href={href} {...edit("callToAction")}>
          {callToAction?.kind === "internal" ? (callToAction.ref.sys.title ?? href) : href}
        </a>
      )}
    </section>
  );
}
