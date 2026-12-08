/// <reference types="astro/client" />

declare namespace App {
  /** What the Aronia middleware puts on each request (src/middleware.ts). */
  interface Locals {
    aronia: import("@aronia-cms/astro").AroniaLocals<import("./aronia.gen").Schema>;
  }
}
