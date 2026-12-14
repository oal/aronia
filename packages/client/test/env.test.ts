import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { isDevelopment, isProduction } from "../src/env.js";

describe("isProduction", () => {
  it("reads NODE_ENV where process exists", () => {
    const env = process.env["NODE_ENV"];
    try {
      process.env["NODE_ENV"] = "production";
      expect(isProduction()).toBe(true);
      process.env["NODE_ENV"] = "development";
      expect(isProduction()).toBe(false);
    } finally {
      process.env["NODE_ENV"] = env;
    }
  });

  it("is false, without throwing, in a bundle that has no process and replaced nothing", () => {
    const saved = globalThis.process;
    try {
      (globalThis as { process?: unknown }).process = undefined;
      expect(isProduction()).toBe(false);
    } finally {
      globalThis.process = saved;
    }
  });

  it("reads the literal bundlers replace, not behind a typeof check that a bundle without process answers first", () => {
    // Vite, webpack and esbuild define process.env.NODE_ENV exactly: a bracketed key or a check of `typeof process`
    // before it would leave a production browser bundle deciding it isn't one.
    const source = readFileSync(new URL("../src/env.ts", import.meta.url), "utf8").replace(/\/\/.*$/gm, "");
    expect(source).toContain("return process.env.NODE_ENV === \"production\";");
    expect(source).not.toMatch(/typeof process|env\[/);
    const replaced = source.match(/try \{([\s\S]*?)\} catch/)![1]!.replace("process.env.NODE_ENV", JSON.stringify("production"));
    const run = new Function(`const process = undefined; ${replaced}`) as () => boolean;
    expect(run()).toBe(true);
  });
});

describe("isDevelopment", () => {
  it("follows Vite's import.meta.env.DEV where Vite transformed the module, before NODE_ENV", () => {
    // Vitest transforms through Vite with DEV true and NODE_ENV "test".
    expect(process.env["NODE_ENV"]).not.toBe("development");
    expect(isDevelopment()).toBe(true);
  });

  it("falls back to NODE_ENV where import.meta.env has no DEV, and to false without process", () => {
    const source = readFileSync(new URL("../src/env.ts", import.meta.url), "utf8");
    const body = source.slice(source.indexOf("export function isDevelopment")).match(/\{([\s\S]*)\}\s*$/)![1]!;
    const run = (meta: unknown, proc: unknown) =>
      (new Function("meta", "process", body.replace("(import.meta as { env?: { DEV?: unknown } })", "meta")) as (m: unknown, p: unknown) => boolean)(meta, proc);
    expect(run({}, { env: { NODE_ENV: "development" } })).toBe(true);
    expect(run({}, { env: { NODE_ENV: "production" } })).toBe(false);
    expect(run({}, { env: {} })).toBe(false);
    expect(run({}, undefined)).toBe(false);
    expect(run({ env: { DEV: false } }, { env: { NODE_ENV: "development" } })).toBe(false);
  });
});
