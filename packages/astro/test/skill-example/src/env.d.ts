declare namespace App {
  interface Locals {
    aronia: import("@aronia-cms/astro").AroniaLocals<import("./aronia.gen").Schema>;
  }
}
