import { describe, expect, it } from "vitest";
import { PLATFORMS, binaryEnvironment, platformPackage, resolveBinary } from "../src/platform.js";

describe("platformPackage", () => {
  it("names one package per platform a binary ships for, and none for others", () => {
    expect(platformPackage("linux", "x64")).toBe("@aronia-cms/cli-linux-x64");
    expect(platformPackage("linux", "arm64")).toBe("@aronia-cms/cli-linux-arm64");
    expect(platformPackage("darwin", "arm64")).toBe("@aronia-cms/cli-darwin-arm64");
    expect(platformPackage("win32", "x64")).toBe("@aronia-cms/cli-win32-x64");
    expect(platformPackage("darwin", "x64")).toBeNull();
    expect(platformPackage("freebsd", "x64")).toBeNull();
    expect(Object.values(PLATFORMS).map((p) => p.rid)).toEqual(["linux-x64", "linux-arm64", "osx-arm64", "win-x64"]);
  });
});

describe("resolveBinary", () => {
  const installed = new Map([
    ["@aronia-cms/cli-linux-x64/bin/aronia", "/project/node_modules/@aronia-cms/cli-linux-x64/bin/aronia"],
    ["@aronia-cms/cli-win32-x64/bin/aronia.exe", "C:\\project\\node_modules\\@aronia-cms\\cli-win32-x64\\bin\\aronia.exe"],
  ]);
  const resolve = (specifier: string) => {
    const found = installed.get(specifier);
    if (!found) throw new Error(`Cannot find module '${specifier}'`);
    return found;
  };

  it("finds the installed platform package's binary (aronia.exe on Windows)", () => {
    expect(resolveBinary({ platform: "linux", arch: "x64", resolve })).toEqual({ kind: "binary", path: "/project/node_modules/@aronia-cms/cli-linux-x64/bin/aronia" });
    expect(resolveBinary({ platform: "win32", arch: "x64", resolve })).toEqual({ kind: "binary", path: "C:\\project\\node_modules\\@aronia-cms\\cli-win32-x64\\bin\\aronia.exe" });
  });

  it("explains a platform without a binary, and a platform package that wasn't installed", () => {
    const unsupported = resolveBinary({ platform: "darwin", arch: "x64", resolve });
    expect(unsupported.kind).toBe("missing");
    expect(unsupported.kind === "missing" && unsupported.message).toMatch(/no native binary for darwin-x64.*dotnet tool install -g Aronia\.Cli/);
    const skipped = resolveBinary({ platform: "linux", arch: "arm64", resolve });
    expect(skipped.kind === "missing" && skipped.message).toMatch(/couldn't find @aronia-cms\/cli-linux-arm64.*optional dependency/);
  });

  it("runs ARONIA_CLI_PATH as it is", () => {
    expect(resolveBinary({ platform: "freebsd", arch: "x64", resolve, override: "/opt/aronia/aronia" })).toEqual({ kind: "binary", path: "/opt/aronia/aronia" });
  });
});

describe("binaryEnvironment", () => {
  it("tells the binary it runs as npx aronia-cms, unless ARONIA_COMMAND says otherwise", () => {
    expect(binaryEnvironment({ PATH: "/usr/bin" })).toEqual({ PATH: "/usr/bin", ARONIA_COMMAND: "npx aronia-cms" });
    expect(binaryEnvironment({ ARONIA_COMMAND: "pnpm exec aronia" })).toEqual({ ARONIA_COMMAND: "pnpm exec aronia" });
  });
});
