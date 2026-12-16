import { useEditable } from "@aronia-cms/tanstack-start";
import type { Article, Hero, Quote } from "../aronia.gen";

/**
 * Renders an article's sections. The list is a discriminated union on `type`, so each branch sees its own component's
 * fields, and a component type added to the model without a branch here is a type error. In preview each field is an
 * editable region keyed by the component's key (`sections[k:…].headline`), so it survives reordering.
 */
export function Sections({ entry, sections }: { entry: Article; sections: (Hero | Quote)[] }) {
  const editable = useEditable();
  if (sections.length === 0) return null;
  return (
    <div className="sections">
      {sections.map((section) => {
        switch (section.type) {
          case "hero":
            return <HeroSection key={section.key} entry={entry} hero={section} />;
          case "quote":
            return (
              <blockquote key={section.key} className="quote">
                <p {...editable.component(entry, "sections", section, "text")}>{section.fields.text}</p>
                {section.fields.attribution !== null && <footer {...editable.component(entry, "sections", section, "attribution")}>{section.fields.attribution}</footer>}
              </blockquote>
            );
          default:
            return assertNever(section);
        }
      })}
    </div>
  );
}

function HeroSection({ entry, hero }: { entry: Article; hero: Hero }) {
  const { headline, text, callToAction } = hero.fields;
  const editable = useEditable();
  // A link to an entry that isn't live here has no URL; it renders as plain text.
  const href = callToAction?.url ?? null;
  return (
    <section className="hero">
      <h2 {...editable.component(entry, "sections", hero, "headline")}>{headline}</h2>
      {text !== null && <p {...editable.component(entry, "sections", hero, "text")}>{text}</p>}
      {/* The banner has no label for its link: an internal link reads as the page's title, an external one as its address. */}
      {href !== null && (
        <a className="button" href={href} {...editable.component(entry, "sections", hero, "callToAction")}>
          {callToAction?.kind === "internal" ? (callToAction.ref.sys.title ?? href) : href}
        </a>
      )}
    </section>
  );
}

function assertNever(value: never): never {
  throw new Error(`Unhandled section: ${JSON.stringify(value)}`);
}
