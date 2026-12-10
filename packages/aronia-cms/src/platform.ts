// Which native aronia binary runs here (docs/spec/08-agents.md#install-and-connect): `npx aronia-cms` installs the wrapper
// package `aronia-cms`, whose optional dependencies are one package per platform (`@aronia-cms/cli-linux-x64`, …), each with
// `os` and `cpu` set so the package manager installs only the one that fits. The launcher finds it and runs it.

/** The platforms a native binary ships for: Node's `process.platform`-`process.arch`, and the .NET runtime identifier it is built for. */
export const PLATFORMS = {
  "linux-x64": { rid: "linux-x64", executable: "aronia" },
  "linux-arm64": { rid: "linux-arm64", executable: "aronia" },
  "darwin-arm64": { rid: "osx-arm64", executable: "aronia" },
  "win32-x64": { rid: "win-x64", executable: "aronia.exe" },
} as const;

export type PlatformKey = keyof typeof PLATFORMS;

/** The platform package for a platform and architecture (`@aronia-cms/cli-linux-x64`), or null when no binary ships for it. */
export function platformPackage(platform: string, arch: string): string | null {
  const key = `${platform}-${arch}`;
  return key in PLATFORMS ? `@aronia-cms/cli-${key}` : null;
}

export interface ResolveOptions {
  platform: string;
  arch: string;
  /** Resolves a module specifier to a file (`require.resolve` from the wrapper). Throws when it isn't installed. */
  resolve: (specifier: string) => string;
  /** An explicit binary (`ARONIA_CLI_PATH`): used as it is. */
  override?: string | undefined;
}

/** What runs: the binary's path, or why there is none (a message that says what to do). */
export type Resolved = { kind: "binary"; path: string } | { kind: "missing"; message: string };

const ALTERNATIVES =
  "Install the CLI another way: `dotnet tool install -g Aronia.Cli` (then `aronia`), a binary from the GitHub release (with its Homebrew " +
  "formula and winget manifests), or set ARONIA_CLI_PATH to an aronia binary.";

/** Finds the native binary for this platform among the wrapper's installed optional dependencies. */
export function resolveBinary(options: ResolveOptions): Resolved {
  if (options.override) return { kind: "binary", path: options.override };
  const key = `${options.platform}-${options.arch}`;
  const name = platformPackage(options.platform, options.arch);
  if (name === null) {
    return {
      kind: "missing",
      message: `aronia has no native binary for ${key}; binaries ship for ${Object.keys(PLATFORMS).join(", ")}. ${ALTERNATIVES}`,
    };
  }
  const executable = PLATFORMS[key as PlatformKey].executable;
  try {
    return { kind: "binary", path: options.resolve(`${name}/bin/${executable}`) };
  } catch {
    return {
      kind: "missing",
      message:
        `aronia couldn't find ${name}, the package with the binary for ${key}. It is an optional dependency of aronia-cms: ` +
        `reinstall without --no-optional (or --omit=optional), and check that your package manager installs optional dependencies. ${ALTERNATIVES}`,
    };
  }
}

/**
 * The environment the binary runs with: the wrapper's own, plus `ARONIA_COMMAND=npx aronia-cms`, so the commands the CLI
 * prints for someone to run (a problem's `fix`, the confirm flow's command line, hints) start the way it was started here,
 * where `aronia` may not be on the PATH. An `ARONIA_COMMAND` already set wins.
 */
export function binaryEnvironment(env: Record<string, string | undefined>): Record<string, string | undefined> {
  return env["ARONIA_COMMAND"] ? env : { ...env, ARONIA_COMMAND: "npx aronia-cms" };
}
