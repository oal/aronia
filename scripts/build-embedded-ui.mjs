// Builds a package that a .NET project embeds (src/EmbeddedUi.targets runs it):
//   node scripts/build-embedded-ui.mjs <package> <entry file in its output> <file listing its inputs> [<script> <output>]
// The script defaults to `build` and the output to the package's dist/; Aronia.Admin.Demo builds the admin's
// `build:demo` into artifacts/admin-demo. The package is a folder under packages/, or else another project of the workspace by
// its name (the sample admin extension).
// A solution's build reaches this from two projects at once, and two builds may run side by side. pnpm's installs and the
// shared packages' dist/ don't take that, so they take turns on a lock, and the one that waited builds only if the other
// didn't already. The lock is a SQLite file's: the system releases it when its holder dies, however it dies.
import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, statSync, utimesSync } from "node:fs";
import { dirname, join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const [name, entry, inputList, script = "build", outputDir = join("packages", name, "dist")] = process.argv.slice(2);
const output = join(root, outputDir, entry);
const project = existsSync(join(root, "packages", name)) ? `@aronia-cms/${name}` : name;

mkdirSync(join(root, "artifacts"), { recursive: true });
const lock = new DatabaseSync(join(root, "artifacts", "embedded-ui.lock"));
lock.exec("PRAGMA busy_timeout = 900000; BEGIN EXCLUSIVE");

const changed = (file) => statSync(file, { throwIfNoEntry: false })?.mtimeMs ?? 0;
const inputs = readFileSync(inputList, "utf8").split(/\r?\n/).filter(Boolean);
if (changed(output) > 0 && inputs.every((file) => changed(file) <= changed(output))) {
  console.log(`${outputDir} was built by another build meanwhile.`);
  process.exit(0);
}

// The admin's tests and stories use Forms' section, so its package is among the admin's. The admin's build leaves it alone:
// Aronia.Forms builds it itself, and may be embedding the files that a second build would empty.
const others = project === "@aronia-cms/admin" ? ` --filter "!@aronia-cms/forms-admin"` : "";
const started = new Date();
for (const command of [
  `pnpm install --frozen-lockfile --filter "${project}..."`,
  ...(script === "build"
    ? [`pnpm --filter "${project}..."${others} build`]
    : [`pnpm --filter "${project}^..."${others} build`, `pnpm --filter "${project}" ${script}`]),
]) {
  const { status } = spawnSync(command, { cwd: root, shell: true, stdio: "inherit" });
  if (status !== 0) process.exit(status ?? 1);
}
// Built from the sources as they were when it started: one saved while it ran is newer, and the next build sees that.
utimesSync(output, started, started);
