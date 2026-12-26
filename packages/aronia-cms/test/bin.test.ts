// The launcher as built (dist/bin.js) with real processes: a stand-in for the native binary (ARONIA_CLI_PATH) that records the
// signals it gets, and a launcher in a process group of its own, as a shell runs it in a terminal.
import { spawn, type ChildProcess } from "node:child_process";
import { chmodSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterEach, beforeEach, describe, expect, it } from "vitest";

const BIN = fileURLToPath(new URL("../dist/bin.js", import.meta.url));

// Writes what happens to it to $STANDIN_LOG. A signal starts a clean-up of $STANDIN_CLEANUP ms, after which it ends by
// $STANDIN_END (a signal) or with $STANDIN_EXIT.
const STAND_IN = `#!/usr/bin/env node
const { appendFileSync, readFileSync, writeSync } = require("node:fs");
const log = (line) => appendFileSync(process.env.STANDIN_LOG, line + "\\n");
const end = () => {
  const signal = process.env.STANDIN_END;
  if (!signal) process.exit(Number(process.env.STANDIN_EXIT ?? 0));
  process.removeAllListeners(signal);
  process.kill(process.pid, signal);
  setTimeout(() => {}, 5000);
};
let cleaning = false;
for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) {
  process.on(signal, () => {
    log(signal);
    if (cleaning) return;
    cleaning = true;
    setTimeout(() => { log("cleaned"); end(); }, Number(process.env.STANDIN_CLEANUP ?? 0));
  });
}
const [mode] = process.argv.slice(2);
if (mode === "echo") {
  process.stdout.write(readFileSync(0));
  process.exit(0);
}
if (mode === "flood") {
  process.stdout.write("x".repeat(4 * 1024 * 1024) + "end\\n", () => process.exit(0));
} else if (mode === "exit") {
  end();
} else {
  log("ready " + process.pid);
  setInterval(() => {}, 1000);
}
`;

interface Launch {
  child: ChildProcess;
  output: () => string;
  /** How the launcher ended. */
  ended: Promise<{ code: number | null; signal: NodeJS.Signals | null }>;
}

const launched: number[] = [];
let folder: string;
let log: string;

beforeEach(() => {
  folder = mkdtempSync(join(tmpdir(), "aronia-bin-"));
  log = join(folder, "log");
  writeFileSync(log, "");
  writeFileSync(join(folder, "aronia"), STAND_IN);
  chmodSync(join(folder, "aronia"), 0o755);
});

afterEach(() => {
  for (const group of launched.splice(0)) {
    try {
      process.kill(-group, "SIGKILL");
    } catch {
      // Everything in it has ended.
    }
  }
  rmSync(folder, { recursive: true, force: true });
});

function launch(args: string[], env: Record<string, string> = {}, input?: string): Launch {
  const child = spawn(process.execPath, [BIN, ...args], {
    detached: true,
    stdio: [input === undefined ? "ignore" : "pipe", "pipe", "pipe"],
    env: { ...process.env, ARONIA_CLI_PATH: join(folder, "aronia"), STANDIN_LOG: log, ...env },
  });
  launched.push(child.pid!);
  let output = "";
  child.stdout!.on("data", (data) => (output += data));
  child.stderr!.on("data", (data) => (output += data));
  child.stdin?.end(input);
  const ended = new Promise<{ code: number | null; signal: NodeJS.Signals | null }>((resolve) =>
    child.on("close", (code, signal) => resolve({ code, signal })),
  );
  return { child, output: () => output, ended };
}

const lines = () => readFileSync(log, "utf8").split("\n").filter(Boolean);
const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

async function until(found: () => boolean): Promise<void> {
  const deadline = Date.now() + 15000;
  while (!found()) {
    if (Date.now() > deadline) throw new Error(`Gave up waiting; the stand-in logged: ${lines().join(", ")}`);
    await sleep(10);
  }
}

/** Starts the launcher and waits until the stand-in handles signals. */
async function running(env: Record<string, string> = {}): Promise<Launch & { binary: number }> {
  const started = launch(["dev"], env);
  await until(() => lines().some((l) => l.startsWith("ready ")));
  // Long enough for the launcher to have started what it starts beside the binary.
  await sleep(200);
  return { ...started, binary: Number(lines()[0]!.split(" ")[1]) };
}

const alive = (pid: number) => {
  try {
    process.kill(pid, 0);
    return true;
  } catch {
    return false;
  }
};

const signals = () => lines().filter((l) => l.startsWith("SIG"));

describe.skipIf(process.platform === "win32")("the launcher", () => {
  for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"] as const) {
    it(`passes on a ${signal} sent to it alone and waits for the binary's clean-up`, async () => {
      const dev = await running({ STANDIN_CLEANUP: "600", STANDIN_EXIT: "7" });

      dev.child.kill(signal);

      expect(await dev.ended).toEqual({ code: 7, signal: null });
      expect(lines().slice(1)).toEqual([signal, "cleaned"]);
    });

    it(`leaves a ${signal} sent to the whole process group to reach the binary once`, async () => {
      const dev = await running({ STANDIN_CLEANUP: "800", STANDIN_EXIT: "7" });

      process.kill(-dev.child.pid!, signal);

      expect(await dev.ended).toEqual({ code: 7, signal: null });
      expect(signals()).toEqual([signal]);
    });
  }

  it("tells the group's signals from its own again after one of each", async () => {
    const dev = await running({ STANDIN_CLEANUP: "2500" });

    process.kill(-dev.child.pid!, "SIGINT");
    await sleep(700);
    process.kill(-dev.child.pid!, "SIGINT");
    await sleep(700);
    dev.child.kill("SIGINT");

    expect(await dev.ended).toEqual({ code: 0, signal: null });
    expect(signals()).toEqual(["SIGINT", "SIGINT", "SIGINT"]);
  });

  it("ends by the signal the binary ended by", async () => {
    const dev = await running({ STANDIN_END: "SIGINT" });

    process.kill(-dev.child.pid!, "SIGINT");

    expect(await dev.ended).toEqual({ code: null, signal: "SIGINT" });
  });

  it("exits with the binary's exit code", async () => {
    expect(await launch(["exit"], { STANDIN_EXIT: "5" }).ended).toEqual({ code: 5, signal: null });
  });

  it("gives the binary its standard input, and loses none of its output", async () => {
    const echo = launch(["echo"], {}, "from stdin");
    expect(await echo.ended).toEqual({ code: 0, signal: null });
    expect(echo.output()).toBe("from stdin");

    const flood = launch(["flood"]);
    expect(await flood.ended).toEqual({ code: 0, signal: null });
    expect(flood.output().length).toBe(4 * 1024 * 1024 + 4);
    expect(flood.output().endsWith("end\n")).toBe(true);
  });

  it("leaves the binary running when it is killed itself", async () => {
    const dev = await running();

    dev.child.kill("SIGKILL");
    await until(() => dev.child.signalCode === "SIGKILL");
    await sleep(300);

    expect(alive(dev.binary)).toBe(true);
    expect(signals()).toEqual([]);
  });

  it("says why when the binary can't be started", async () => {
    const missing = launch([], { ARONIA_CLI_PATH: join(folder, "nothing") });

    expect(await missing.ended).toEqual({ code: 1, signal: null });
    expect(missing.output()).toContain("aronia couldn't start");
  });
});
