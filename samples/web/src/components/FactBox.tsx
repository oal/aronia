import { RichText, useEditable } from "@aronia-cms/tanstack-start";
import type { Article, FactBox as FactBoxComponent } from "../aronia.gen";
import { wordsOf } from "../i18n";

/**
 * The article's fact box: one component holding a list of facts, an object (its source, with a link) and a short rich
 * text note in the basic subset. In preview each part is an editable region under the component's field.
 */
export function FactBox({ entry, box }: { entry: Article; box: FactBoxComponent }) {
  const editable = useEditable();
  const { title, facts, source, note } = box.fields;
  const words = wordsOf(entry.locale);
  const sourceHref = source.link?.url ?? null;
  return (
    <aside className="fact-box" aria-labelledby={`facts-${box.key}`}>
      <h2 id={`facts-${box.key}`} {...editable.component(entry, "factBox", box, "title")}>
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
        <div className="fact-note" {...editable.component(entry, "factBox", box, "note")}>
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
