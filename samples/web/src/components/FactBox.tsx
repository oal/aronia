import { useContext } from "react";
import { RichText, type ComponentViewProps } from "@aronia-cms/tanstack-start";
import type { FactBox as FactBoxComponent } from "../aronia.gen";
import { wordsOf } from "../i18n";
import { PageLocale } from "./locale";

/**
 * The article's fact box: one component holding a list of facts, an object (its source, with a link) and a short rich
 * text note in the basic subset. In preview `edit` makes each part an editable region.
 */
export function FactBox({ fields, componentKey, edit }: ComponentViewProps<FactBoxComponent>) {
  const { title, facts, source, note } = fields;
  const words = wordsOf(useContext(PageLocale));
  const sourceHref = source.link?.url ?? null;
  return (
    <aside className="fact-box" aria-labelledby={`facts-${componentKey}`}>
      <h2 id={`facts-${componentKey}`} {...edit("title")}>
        {title}
      </h2>
      {facts.length > 0 && (
        <ul>
          {facts.map((fact) => (
            <li key={fact.key}>{fact.fields.text}</li>
          ))}
        </ul>
      )}
      {note.content.length > 0 && (
        <div className="fact-note" {...edit("note")}>
          <RichText value={note} />
        </div>
      )}
      {source.name !== null && (
        <p className="fact-source">
          {`${words.source}: `}{sourceHref !== null ? <a href={sourceHref}>{source.name}</a> : source.name}
        </p>
      )}
    </aside>
  );
}
