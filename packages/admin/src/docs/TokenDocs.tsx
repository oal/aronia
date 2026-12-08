// The token pages' tables (src/docs/Tokens.mdx), read from styles.css itself so they can't drift from it. Storybook
// only: the docs pages aren't under the admin's CSP, so the swatches and samples set their styles inline.
import type { CSSProperties, ReactNode } from "react";
import css from "../styles.css?raw";
import { parseTokens, resolve, themes, type Token } from "./tokens.js";

const set = parseTokens(css);
const { light, dark } = themes(set);

const cell: CSSProperties = { padding: "8px 12px 8px 0", borderBottom: "1px solid var(--border)", verticalAlign: "middle", textAlign: "left" };
const mono: CSSProperties = { fontFamily: "ui-monospace, monospace", fontSize: 13 };

function Table({ head, children }: { head: string[]; children: ReactNode }) {
  return (
    <table style={{ borderCollapse: "collapse", width: "100%", margin: "12px 0 28px" }}>
      <thead>
        <tr>
          {head.map((h) => (
            <th key={h} style={{ ...cell, fontSize: 13 }}>
              {h}
            </th>
          ))}
        </tr>
      </thead>
      <tbody>{children}</tbody>
    </table>
  );
}

function Swatch({ color }: { color: string }) {
  return <span aria-hidden="true" style={{ display: "inline-block", width: 40, height: 28, borderRadius: 6, background: color, border: "1px solid rgb(0 0 0 / 0.12)", verticalAlign: "middle" }} />;
}

const tokensIn = (prefix: string): Token[] => set.light.filter((t) => t.group.startsWith(prefix));

/** Every colour token by group, with its light and dark value. */
export function ColourTokens() {
  const groups = [...new Set(tokensIn("Colour").map((t) => t.group))];
  return (
    <>
      {groups.map((group) => (
        <section key={group}>
          <h3>{group.replace(/^Colour:\s*/, "")}</h3>
          <Table head={["Token", "Light", "", "Dark", ""]}>
            {tokensIn(group).map((t) => {
              const l = resolve(t.value, light);
              const d = resolve(dark.get(t.name) ?? t.value, dark);
              return (
                <tr key={t.name}>
                  <td style={{ ...cell, ...mono }}>--{t.name}</td>
                  <td style={cell}>
                    <Swatch color={l} />
                  </td>
                  <td style={{ ...cell, ...mono }}>{t.value === l ? l : `${t.value} = ${l}`}</td>
                  <td style={cell}>
                    <Swatch color={d} />
                  </td>
                  <td style={{ ...cell, ...mono }}>{d}</td>
                </tr>
              );
            })}
          </Table>
        </section>
      ))}
    </>
  );
}

/** The type scale and weights, each set in Figtree at its size. */
export function TypeScale() {
  return (
    <>
      <Table head={["Token", "Size", "Sample"]}>
        {tokensIn("Type")
          .filter((t) => t.name.startsWith("text-"))
          .map((t) => (
            <tr key={t.name}>
              <td style={{ ...cell, ...mono }}>--{t.name}</td>
              <td style={{ ...cell, ...mono }}>{t.value}</td>
              <td style={{ ...cell, fontFamily: "var(--font)", fontSize: `var(--${t.name})` }}>Planning a spring garden · Planlegg en vårhage</td>
            </tr>
          ))}
      </Table>
      <Table head={["Token", "Weight", "Sample"]}>
        {tokensIn("Type")
          .filter((t) => t.name.startsWith("weight-"))
          .map((t) => (
            <tr key={t.name}>
              <td style={{ ...cell, ...mono }}>--{t.name}</td>
              <td style={{ ...cell, ...mono }}>{t.value}</td>
              <td style={{ ...cell, fontFamily: "var(--font)", fontSize: 18, fontWeight: `var(--${t.name})` as CSSProperties["fontWeight"] }}>Edits go to the shared draft</td>
            </tr>
          ))}
      </Table>
      <Table head={["Token", "Value"]}>
        {tokensIn("Type")
          .filter((t) => t.name.startsWith("font"))
          .map((t) => (
            <tr key={t.name}>
              <td style={{ ...cell, ...mono }}>--{t.name}</td>
              <td style={{ ...cell, fontFamily: `var(--${t.name})` }}>{t.value}</td>
            </tr>
          ))}
      </Table>
    </>
  );
}

/** The spacing steps (a 4px grid) as bars. */
export function SpaceScale() {
  return (
    <Table head={["Token", "Value", ""]}>
      {tokensIn("Space").map((t) => (
        <tr key={t.name}>
          <td style={{ ...cell, ...mono }}>--{t.name}</td>
          <td style={{ ...cell, ...mono }}>{t.value}</td>
          <td style={cell}>
            <span aria-hidden="true" style={{ display: "inline-block", height: 12, width: t.value, background: "var(--accent)", borderRadius: 2 }} />
          </td>
        </tr>
      ))}
    </Table>
  );
}

/** The corner radii, each on a box. */
export function Radii() {
  return (
    <Table head={["Token", "Value", "Used for", ""]}>
      {tokensIn("Radius").map((t) => (
        <tr key={t.name}>
          <td style={{ ...cell, ...mono }}>--{t.name}</td>
          <td style={{ ...cell, ...mono }}>{t.value}</td>
          <td style={cell}>{RADIUS_USE[t.name] ?? ""}</td>
          <td style={cell}>
            <span aria-hidden="true" style={{ display: "inline-block", width: 56, height: 36, borderRadius: t.value, border: "1.5px solid var(--control-border)", background: "var(--surface-2)" }} />
          </td>
        </tr>
      ))}
    </Table>
  );
}

const RADIUS_USE: { [name: string]: string } = {
  "radius-sm": "Chips, tokens, badges, menu items",
  radius: "Controls and fields: buttons, inputs, selects, notices",
  "radius-lg": "Panels, dialogs, popovers",
  "radius-pill": "People (avatars) and counts",
};

/** The three elevations, light and dark. */
export function Elevation() {
  const names = tokensIn("Elevation").map((t) => t.name);
  return (
    <Table head={["Token", "Light", "Dark"]}>
      {names.map((name) => (
        <tr key={name}>
          <td style={{ ...cell, ...mono }}>--{name}</td>
          <td style={{ ...cell, background: light.get("bg"), padding: 20 }}>
            <span style={{ display: "block", width: 120, height: 56, borderRadius: 10, background: light.get("surface"), boxShadow: light.get(name) }} />
          </td>
          <td style={{ ...cell, background: dark.get("bg"), padding: 20 }}>
            <span style={{ display: "block", width: 120, height: 56, borderRadius: 10, background: dark.get("surface"), boxShadow: dark.get(name) }} />
          </td>
        </tr>
      ))}
    </Table>
  );
}

/** The focus ring on a field and a button, light and dark. */
export function FocusRing() {
  const sample = (theme: Map<string, string>) => (
    <div style={{ display: "flex", gap: 20, alignItems: "center", padding: 20, background: theme.get("bg"), borderRadius: 10 }}>
      <span style={{ display: "inline-flex", alignItems: "center", height: 38, padding: "0 14px", borderRadius: 6, background: theme.get("surface"), color: theme.get("text"), border: `1px solid ${theme.get("border-strong")}`, outline: `2px solid ${theme.get("focus")}`, outlineOffset: 2, fontFamily: "var(--font)", fontWeight: 600 }}>
        Button
      </span>
      <span style={{ display: "inline-flex", alignItems: "center", width: 220, height: 40, padding: "0 12px", borderRadius: 6, background: theme.get("surface"), color: theme.get("text"), border: `1px solid ${theme.get("focus")}`, outline: `2px solid ${theme.get("focus")}`, outlineOffset: -1, boxShadow: `0 0 0 4px ${theme.get("accent-soft")}`, fontFamily: "var(--font)" }}>
        Field
      </span>
    </div>
  );
  return (
    <div style={{ display: "grid", gap: 12, margin: "12px 0 28px" }}>
      {sample(light)}
      {sample(dark)}
    </div>
  );
}
