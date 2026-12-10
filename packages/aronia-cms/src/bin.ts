#!/usr/bin/env node
// `npx aronia-cms …`: runs the native aronia binary for this platform with the same arguments, standard streams and exit code.

import { spawnSync } from "node:child_process";
import { createRequire } from "node:module";
import { binaryEnvironment, resolveBinary } from "./platform.js";

const require = createRequire(import.meta.url);
const resolved = resolveBinary({ platform: process.platform, arch: process.arch, resolve: (s) => require.resolve(s), override: process.env["ARONIA_CLI_PATH"] });
if (resolved.kind === "missing") {
  process.stderr.write(`${resolved.message}\n`);
  process.exit(1);
}
const result = spawnSync(resolved.path, process.argv.slice(2), { stdio: "inherit", windowsHide: true, env: binaryEnvironment(process.env) });
if (result.error) {
  process.stderr.write(`aronia couldn't start ${resolved.path}: ${result.error.message}\n`);
  process.exit(1);
}
if (result.signal) process.kill(process.pid, result.signal);
process.exit(result.status ?? 1);
