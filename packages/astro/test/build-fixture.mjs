// Builds the fixture site in its own process (test/loader.test.ts): Astro's programmatic build, printing any error in
// full (the CLI's error reporting hides some). A second argument sets the log level.
import { build } from "astro";

try {
  await build({ root: process.argv[2], logLevel: process.argv[3] ?? "error" });
} catch (error) {
  console.error(error);
  process.exit(1);
}
