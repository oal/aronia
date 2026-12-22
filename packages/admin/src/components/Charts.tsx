// The admin's charts (packages/admin/DESIGN.md, Charts): a line of a number per day, the same line small in a table's
// row, and bars. One series a chart, people violet and AI grey, and always named in words beside it. Drawn as SVG with
// attributes and classes; the one computed place (the tip over a day) is set as a property on its element, so nothing
// needs an inline style, which the page's CSP refuses. A line is read by day with the arrow keys, or as a table.
import { useId, useLayoutEffect, useRef, useState, type KeyboardEvent, type ReactNode, type RefObject } from "react";
import { useI18n } from "../i18n/i18n.js";
import { dayAfter } from "../model/statistics.js";
import { Button } from "./ui.js";

/** Whose reading a chart shows: people's, or AI's. */
export type ChartTone = "people" | "ai";

/** An element's width as it is laid out, and again when it changes; null before it is known. */
export function useWidth(ref: RefObject<HTMLElement | null>): number | null {
  const [width, setWidth] = useState<number | null>(null);
  useLayoutEffect(() => {
    const el = ref.current;
    if (!el) return;
    const read = () => setWidth(el.clientWidth || null);
    read();
    if (typeof ResizeObserver !== "function") return;
    const observer = new ResizeObserver(read);
    observer.observe(el);
    return () => observer.disconnect();
  }, [ref]);
  return width;
}

/** The axis' top: a round number at or over the highest value, whose half is whole. */
export function axisTop(highest: number): number {
  const step = 10 ** Math.floor(Math.log10(Math.max(highest, 4)));
  return [1, 2, 4, 6, 8, 10].map((m) => m * step).find((top) => top >= Math.max(highest, 4) && top % 2 === 0) ?? 10 * step;
}

/** A number per day as a line, with the days something was published marked on it. */
export function LineChart({
  values,
  from,
  label,
  unit,
  column,
  published = [],
  tone,
  height = 160,
  note,
}: {
  /** A value per day. */
  values: readonly number[];
  /** The first value's day (ISO, UTC). */
  from: string;
  label: string;
  /** A value in words ("84 views"). */
  unit: (value: number) => string;
  /** The values' heading in the table. */
  column: string;
  /** The days (ISO) it was published. */
  published?: readonly string[];
  tone: ChartTone;
  height?: number;
  /** A line under the chart. */
  note?: ReactNode;
}) {
  const { t, day, number } = useI18n();
  const box = useRef<HTMLDivElement>(null);
  const tip = useRef<HTMLDivElement>(null);
  const width = useWidth(box) ?? 480;
  const keys = useId();
  const [at, setAt] = useState<number | null>(null);
  const [table, setTable] = useState(false);
  const last = values.length - 1;
  const top = axisTop(Math.max(0, ...values));
  const marks = [...new Set(published)].map((d) => Math.round((Date.parse(d) - Date.parse(from)) / 86_400_000)).filter((i) => i >= 0 && i <= last);
  const left = number(top).length * 7 + 12;
  const right = 8;
  const above = marks.length > 0 ? 26 : 10;
  const below = 24;
  const x = (i: number) => left + (last === 0 ? 0 : i / last) * (width - left - right);
  const y = (value: number) => above + (1 - value / top) * (height - above - below);
  const shown = at === null ? null : Math.min(at, last);
  useLayoutEffect(() => {
    if (shown !== null) tip.current?.style.setProperty("--chart-x", `${Math.round(Math.min(Math.max(x(shown), 64), width - 64))}px`);
  });
  const line = values.map((v, i) => `${i === 0 ? "M" : "L"}${x(i).toFixed(1)},${y(v).toFixed(1)}`).join("");
  // Days named under the line: as many as have room, counted back from the last.
  const every = Math.max(1, Math.ceil(values.length / Math.max(2, Math.min(6, Math.floor((width - left - right) / 78)))));
  const say = (i: number) => `${t("stats.chart.day", { date: day(dayAfter(from, i), "long"), value: unit(values[i] ?? 0) })}${marks.includes(i) ? `. ${t("stats.chart.published")}` : ""}`;
  const onKey = (event: KeyboardEvent) => {
    // With a modifier an arrow is the browser's (Alt+Left goes back) or the system's.
    if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    const now = shown ?? last;
    const next = { ArrowLeft: now - 1, ArrowRight: shown === null ? last : now + 1, ArrowUp: now + 7, ArrowDown: now - 7, Home: 0, End: last }[event.key];
    if (next === undefined) return;
    event.preventDefault();
    setAt(Math.max(0, Math.min(last, next)));
  };
  const show = (clientX: number) => {
    const rect = box.current?.getBoundingClientRect();
    if (rect && rect.width > 0) setAt(Math.max(0, Math.min(last, Math.round(((clientX - rect.left - left) / (width - left - right)) * last))));
  };
  return (
    <div className={`chart chart-${tone}`} data-testid="chart">
      {/* The width is read here, so it holds in the table too. */}
      <div ref={box} className="chart-box">
        {table ? (
          <div className="chart-table" role="region" tabIndex={0} aria-label={label}>
            <table>
              <thead>
                <tr>
                  <th scope="col">{t("stats.chart.dayColumn")}</th>
                  <th scope="col">{column}</th>
                </tr>
              </thead>
              <tbody>
                {values.map((v, i) => (
                  <tr key={i}>
                    <th scope="row">
                      {day(dayAfter(from, i))}
                      {marks.includes(i) ? <span className="chart-table-mark">{t("stats.chart.published")}</span> : null}
                    </th>
                    <td>{number(v)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : (
          <div
            className="chart-plot"
            role="application"
            tabIndex={0}
            aria-label={label}
            aria-describedby={keys}
            onKeyDown={onKey}
            onBlur={() => setAt(null)}
            onPointerMove={(e) => show(e.clientX)}
            onPointerDown={(e) => show(e.clientX)}
            onPointerLeave={(e) => (e.pointerType === "mouse" ? setAt(null) : undefined)}
          >
            <svg width={width} height={height} aria-hidden="true">
              {[0, top / 2, top].map((v) => (
                <g key={v}>
                  <line x1={left} x2={width - right} y1={y(v)} y2={y(v)} className="chart-grid" />
                  <text x={left - 8} y={y(v) + 4} textAnchor="end">
                    {number(v)}
                  </text>
                </g>
              ))}
              {values.map((_, i) =>
                (last - i) % every === 0 && (i === last || x(i) >= left + 14) ? (
                  <text key={i} x={x(i)} y={height - 6} textAnchor={i === last ? "end" : "middle"}>
                    {day(dayAfter(from, i))}
                  </text>
                ) : null,
              )}
              {marks.map((i, n) => (
                <g key={i}>
                  <line x1={x(i)} x2={x(i)} y1={above - 7} y2={height - below} className="chart-publish" />
                  {/* Named where there is room beside the mark before it; the days' own text says it for each. */}
                  {n === 0 || x(i) - x(marks[n - 1] ?? 0) > 72 ? (
                    <text x={x(i)} y={12} textAnchor={x(i) > width - 36 ? "end" : x(i) < left + 36 ? "start" : "middle"}>
                      {t("stats.chart.published")}
                    </text>
                  ) : null}
                </g>
              ))}
              <path d={`${line}L${x(last)},${y(0)}L${x(0)},${y(0)}Z`} className="chart-area" />
              <path d={line} className="chart-line" />
              {shown === null ? (
                <circle cx={x(last)} cy={y(values[last] ?? 0)} r={4} className="chart-dot" />
              ) : (
                <>
                  <line x1={x(shown)} x2={x(shown)} y1={above} y2={height - below} className="chart-cross" />
                  <circle cx={x(shown)} cy={y(values[shown] ?? 0)} r={5} className="chart-dot" />
                </>
              )}
            </svg>
            {shown === null ? null : (
              <div ref={tip} className="chart-tip" aria-hidden="true">
                <strong>{unit(values[shown] ?? 0)}</strong>
                <span>{day(dayAfter(from, shown))}</span>
              </div>
            )}
          </div>
        )}
      </div>
      <span id={keys} hidden>
        {t("stats.chart.keys")}
      </span>
      <span className="visually-hidden" role="status">
        {shown === null || table ? "" : say(shown)}
      </span>
      <div className="chart-foot">
        {note ? <span className="chart-note">{note}</span> : null}
        <Button size="sm" variant="quiet" className="chart-toggle" onPress={() => setTable(!table)}>
          {t(table ? "stats.chart.asChart" : "stats.chart.asTable")}
          <span className="visually-hidden">: {label}</span>
        </Button>
      </div>
    </div>
  );
}

/** A row's line: its shape alone, unnumbered, so it is hidden from assistive technology and its change is said in words beside it. */
export function Spark({ values, tone }: { values: readonly number[]; tone: ChartTone }) {
  // Few enough points to read at this size: whole groups of days, the odd ones at the start left out.
  const size = Math.max(1, Math.floor(values.length / 14));
  const count = Math.max(1, Math.floor(values.length / size));
  const skip = values.length - count * size;
  const points = Array.from({ length: count }, (_, i) => values.slice(skip + i * size, skip + (i + 1) * size).reduce((a, b) => a + b, 0));
  const highest = Math.max(...points, 1);
  const d = points.map((v, i) => `${i === 0 ? "M" : "L"}${(2 + (count === 1 ? 0 : i / (count - 1)) * 84).toFixed(1)},${(23 - (v / highest) * 20).toFixed(1)}`).join("");
  return (
    <svg className={`spark chart-${tone}`} width={88} height={26} aria-hidden="true">
      <path d={d} className="chart-line" />
    </svg>
  );
}

export interface Bar {
  id: string;
  name: ReactNode;
  detail?: string | undefined;
  value: number;
}

/** Numbers side by side as bars from one line, each with its name and value in text. */
export function Bars({ rows, tone, label }: { rows: readonly Bar[]; tone: ChartTone; label: string }) {
  const { number } = useI18n();
  const highest = Math.max(...rows.map((r) => r.value), 1);
  return (
    <ul className={`bars chart-${tone}`} aria-label={label}>
      {rows.map((row) => (
        <li key={row.id}>
          <span className="bar-name">
            {row.name}
            {row.detail ? <span className="bar-detail">{row.detail}</span> : null}
          </span>
          <span className="bar-value">{number(row.value)}</span>
          <svg width="100%" height={8} aria-hidden="true">
            <rect width="100%" height={8} rx={4} className="bar-track" />
            {row.value > 0 ? <rect width={`${Math.max(1, (row.value / highest) * 100)}%`} height={8} rx={4} className="bar-fill" /> : null}
          </svg>
        </li>
      ))}
    </ul>
  );
}
