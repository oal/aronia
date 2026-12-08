import { aroniaGlobalSetup } from "@aronia-cms/testing/playwright";
import { seed } from "./seed";

export default aroniaGlobalSetup(seed, { site: "main" });
