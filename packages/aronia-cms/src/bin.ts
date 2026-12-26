#!/usr/bin/env node
// `npx aronia-cms …`: runs the native aronia binary for this platform with the same arguments, standard streams and exit code.

import { spawn, spawnSync, type ChildProcess } from "node:child_process";
import { createRequire } from "node:module";
import { constants } from "node:os";
import { binaryEnvironment, resolveBinary } from "./platform.js";

/** The signals that ask a process to end, from a terminal or from a program. */
const ENDING = ["SIGINT", "SIGTERM", "SIGHUP"] as const;

/** How long after a signal the sentinel's end is waited for. */
const SETTLE_MS = 150;

const require = createRequire(import.meta.url);
const resolved = resolveBinary({ platform: process.platform, arch: process.arch, resolve: (s) => require.resolve(s), override: process.env["ARONIA_CLI_PATH"] });
if (resolved.kind === "missing") {
  process.stderr.write(`${resolved.message}\n`);
  process.exit(1);
}
const options = { stdio: "inherit", windowsHide: true, env: binaryEnvironment(process.env) } as const;
if (process.platform === "win32") {
  const result = spawnSync(resolved.path, process.argv.slice(2), options);
  if (result.error) failed(result.error);
  process.exit(result.status ?? 1);
} else {
  run(resolved.path);
}

function failed(error: Error): never {
  process.stderr.write(`aronia couldn't start ${resolved.kind === "binary" ? resolved.path : "aronia"}: ${error.message}\n`);
  process.exit(1);
}

/**
 * Runs the binary and waits for it, so the shell gets its prompt back when the binary has ended and not before. A signal
 * sent to this process alone is passed on. One sent to the whole process group (Ctrl+C in a terminal) has reached the
 * binary already, and passing it on would be a second one, which `aronia dev` can take for "stop at once". Node doesn't say
 * who a signal was sent to, so a `cat` in the same group, which every signal to the group also ends, tells them apart.
 * Killing this process outright (SIGKILL) leaves the binary running.
 */
function run(path: string): void {
  let sentinel = startSentinel();
  const settling = new Set<NodeJS.Signals>();
  let child: ChildProcess | undefined;
  for (const signal of ENDING) {
    process.on(signal, () => {
      if (settling.has(signal)) return;
      settling.add(signal);
      // setImmediate: after a stall, the timer is due before the loop has seen that the sentinel ended.
      setTimeout(() => setImmediate(() => {
        settling.delete(signal);
        if (sentinel.signalCode !== signal) child?.kill(signal);
        if (sentinel.signalCode !== null || sentinel.exitCode !== null) sentinel = startSentinel();
      }), SETTLE_MS);
    });
  }
  child = spawn(path, process.argv.slice(2), options);
  child.on("error", failed);
  child.on("exit", (code, signal) => {
    if (!signal) process.exit(code ?? 1);
    // End by the same signal, so a shell sees what it would have seen of the binary. Node ignores some (SIGPIPE): the
    // timer then exits with the code a shell gives such an end.
    process.removeAllListeners(signal);
    process.kill(process.pid, signal);
    setTimeout(() => process.exit(128 + constants.signals[signal]), 500);
  });
}

/** A process that does nothing until a signal or the end of this one (its stdin) ends it. Without `cat`, every signal is passed on. */
function startSentinel(): ChildProcess {
  const sentinel = spawn("cat", [], { stdio: ["pipe", "ignore", "ignore"] });
  sentinel.on("error", () => {});
  return sentinel;
}
