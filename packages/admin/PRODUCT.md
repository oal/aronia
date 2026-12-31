# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

## Users

Editors: communications and marketing people at organisations whose websites run on Aronia. They are not
developers, use the admin several hours a week, and are used to the editors of established CMSs. Their job is to write,
illustrate, translate, review and publish their site's content, and to review and approve what AI agents drafted in
their own changesets. The site's developers use the CLI and MCP and only visit the admin occasionally.

## Product Purpose

The admin (`/admin`) is the editor's whole surface for Aronia, a code-first CMS on .NET and Postgres: an editor who
never opens a terminal can do every content task by hand, and is where people preview, review, approve and publish
agents' work. Success: editing feels safe and quick, and an editor always knows where an edit goes and what will go live.

## Positioning

Agents are first-class authors. Every agent works in its own changeset; people see, preview and approve that work
before it publishes. Changesets with field-level merge, a shared draft, edit leases between people, and approvals with
step-up and four-eyes are the mechanism: nothing goes live by accident, and nobody publishes someone else's unrelated edits.

## Operating Context

- Desktop first, usable on a tablet; on a phone: Today, reviewing and approving, small text edits.
- Editors work in the shared draft or in a changeset (the working-in switch); several people and agents edit at once.
- The client's own front end (any SSR framework) fills the stage, in an iframe. The form is a drawer beside it.
- One panel (Site, Today, Assistant), the stage, and one bar with the place and the main action.
- Ctrl/Cmd-K for Find, keyboard paths through the tree and editor.

## Capabilities and Constraints

- Calls the Authoring API only and holds no rules; it shows what the core answered (warnings, refusals, conflicts).
- Strict CSP: no inline script or style; one stylesheet; the editor's TipTap renders no `style` attribute.
- English and Norwegian Bokmål for every string (Norwegian runs longer).
- Light and dark mode. Fonts must be served from the bundle (no hosted font stylesheets).
- Domain words follow GLOSSARY.md: entry, variant, version, component, reference, asset. The texts say request for a
  changeset and draft for the shared draft.

## Brand Commitments

The name Aronia stays. The current mark (a blue rounded square with "o.") and the blue accent are not binding; a
redesign may replace them.

## Evidence on Hand

The sample model (landing pages, articles, news pages, authors, tags, site settings, a menu) and the e2e seed content
are the realistic content to show. Screenshots of the current admin: `artifacts/admin-shots/`. No customer names,
logos or testimonials exist; don't invent any.

## Product Principles

1. Always show where an edit goes and what will go live.
2. People approve what agents did; make agents' work visible, never hidden.
3. The core decides; the admin explains its answers in plain words.
4. Calm under concurrency: others' edits, leases and conflicts are shown, not alarming.

## Accessibility & Inclusion

WCAG 2.2 AA: keyboard-only paths with visible focus everywhere, reflow at 320 px, reduced motion, AA contrast in both
modes, target size.
