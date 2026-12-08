// Builds the fixture site in its own process (test/loader.test.ts): Astro's programmatic build, printing any error in
// full (the CLI's error reporting hides some).
import { build } from "astro";

try {
  await build({ root: process.argv[2], logLevel: "error" });
} catch (error) {
  console.error(error);
  process.exit(1);
}
