// Starts a built Astro server on a port the OS gives it and reads that port back, so no other test can answer for it.
// The Node adapter's `startServer` export binds `PORT=0` and exposes the listening server; `ASTRO_NODE_AUTOSTART=disabled`
// keeps the entry from starting a second one when it is imported.
import { spawn, type ChildProcess } from "node:child_process";
import { pathToFileURL } from "node:url";

const STARTER = `
process.env.ASTRO_NODE_AUTOSTART = "disabled";
const entry = await import(process.argv[1]);
const { server } = await entry.startServer();
const http = server.server;
if (!http.listening) await new Promise((resolve, reject) => { http.once("listening", resolve); http.once("error", reject); });
console.log("__ARONIA_BUILT_SERVER_PORT__=" + http.address().port);
`;

export interface BuiltServer {
  child: ChildProcess;
  site: string;
  output: () => string;
}

export async function startBuiltServer(entry: string, env: Record<string, string> = {}): Promise<BuiltServer> {
  const { ARONIA_URL: _, NODE_ENV: __, VITEST: ___, ...own } = process.env;
  const child = spawn(process.execPath, ["--input-type=module", "-e", STARTER, pathToFileURL(entry).href], {
    env: { ...own, ASTRO_TELEMETRY_DISABLED: "1", NODE_ENV: "production", HOST: "127.0.0.1", PORT: "0", ...env },
  });
  let output = "";
  child.stdout?.on("data", (data: Buffer) => (output += data.toString()));
  child.stderr?.on("data", (data: Buffer) => (output += data.toString()));
  const failed = (error: Error): Error => {
    if (child.exitCode === null && child.signalCode === null) child.kill();
    return error;
  };
  const port = await new Promise<number>((resolve, reject) => {
    let settled = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const finish = (error?: Error, value?: number): void => {
      if (settled) return;
      settled = true;
      if (timer !== undefined) clearTimeout(timer);
      if (error) reject(failed(error));
      else resolve(value!);
    };
    timer = setTimeout(() => finish(new Error(`the built server didn't give its port:\n${output}`)), 15_000);
    const read = (): void => {
      const match = /^__ARONIA_BUILT_SERVER_PORT__=(\d+)\r?\n/m.exec(output);
      if (match) finish(undefined, Number(match[1]));
    };
    child.once("error", (error) => finish(new Error(`the built server couldn't start: ${error.message}\n${output}`)));
    child.once("close", (code, signal) => finish(new Error(`the built server exited before giving its port (${code ?? signal}):\n${output}`)));
    child.stdout?.on("data", read);
  });
  const site = `http://127.0.0.1:${port}`;
  const until = Date.now() + 15_000;
  for (;;) {
    try {
      const response = await fetch(`${site}/`, { signal: AbortSignal.timeout(5_000) });
      await response.arrayBuffer();
      return { child, site, output: () => output };
    } catch (error) {
      if (child.exitCode !== null || child.signalCode !== null) {
        throw new Error(`the built server exited before answering:\n${output}`);
      }
      if (Date.now() >= until) {
        throw failed(new Error(`the built server didn't answer on ${site}: ${String(error)}\n${output}`));
      }
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
  }
}
