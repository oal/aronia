#!/usr/bin/env bash
# The M8-C proof (docs/spec/12-roadmap.md) in a real browser: the review and approval UI the host serves at /admin, and
# since M11-B the admin's shell (Home, the changeset list, Settings) in English and Norwegian, light and dark.
#
#   1. Postgres 18 in Podman, the fake OIDC provider (scripts/mcp-claude.mjs oidc) for "Claude", and the sample host
#      (AddMcp() and AddAdmin()) on http://localhost (WebAuthn needs a host name, not an IP address), with changesets an
#      agent wrote needing a person's approval and a short step-up window (Aronia:Approvals:StepUpWindow).
#   2. A published front page; Ola (ola@example.com) invited as an administrator (the invitation email lands in a folder).
#   3. "Claude" signs in over OAuth, edits the front page through /mcp into its changeset and asks for a review
#      (request_review), getting the approval page's URL.
#   4. Headless Chromium (Playwright, with its virtual WebAuthn authenticator; scripts/admin-e2e.mjs): Ola registers a
#      passkey from the invitation, opens the approval URL, sees the rendered diff, is asked to step up, confirms with
#      her passkey and the page approves; an edit after the approval shows it dropped; approved again, it publishes;
#      Settings revokes Claude's connection and adds and removes a passkey; sign-out from the person's menu.
#   5. Before that, realistic work for the shell (scripts/admin-shots.mjs: Ola's pages and drafts, Kari's changeset in
#      review and her open one, Ola's open and scheduled ones, a writing assistant's open changeset), and the screenshot
#      tour: Home, the changeset list, a review page, Settings and Passkeys in both languages and themes at desktop and
#      phone width, each checked with axe-core (no serious or critical violations) and for CSP violations, saved to
#      artifacts/admin-shots/m16/ (m11-c before M16-B); then (M11-D) the host's own pages in their languages: the sign-in page in Norwegian
#      (light) and English (dark), Ingrid's invitation page and email in the Norwegian she was invited in, and the
#      step-up page (since M12-B in the admin's look: the host's stylesheet, no inline styles, the mark), saved to
#      artifacts/admin-shots/m12-b/ (the email as an .html page and its PNG).
#   6. Since M12-A, the entry editor (scripts/admin-shots.mjs editorFlow): an article with every kind the sample model
#      has; a text field autosaved; a component added and moved; an image uploaded in place; a conflict between two of
#      Ola's browsers (Keep yours) and one with Kari's change (Take theirs); the problems panel; Kari's lease taken over,
#      and Kari taking the article over (read-only until taken back); axe and CSP checked, screenshots in
#      artifacts/admin-shots/m12-a/.
#   7. Since M12-B (scripts/admin-shots.mjs m12bFlow): Add locale from the locale switcher (a copy of English), translation
#      mode with Copy, the history with a diff between two versions and Restore, Discard, a conflict marker resolved,
#      working in a new changeset from the bar (its edge, the editor following it) and the picker's Create new
#      there; each checked over the API, with axe and CSP; screenshots in artifacts/admin-shots/m12-b/.
#   8. Since M13-A rich text (m13aFlow, artifacts/admin-shots/m13-a/), and since M13-B the preview pane (m13bFlow): the
#      sample front end (samples/web, built and served on http://localhost, the same site as the host) is the host's
#      preview site (Aronia:Sites:main:PreviewUrl); the article's page shows beside the form, an edit shows there after
#      autosave, a region clicked there focuses its field, a focused field outlines its regions there, an author shows
#      the page that uses it, the view menu sizes the page, Browse follows its links at 1024 px, and on a phone the drawer
#      covers the page; axe and CSP;
#      screenshots in artifacts/admin-shots/m13-b/.
#   9. Since M14-A (m14aFlow): the Content section (the page tree with statuses and a lease, a keyboard move, a drag move,
#      Move to…, New child page, a type's list with filters, delete and restore under the deleted filter, changeset mode,
#      phone width) and the preview's carry-overs (an image uploaded in place and never published, a client-side
#      navigation heard, two tabs on different layers); then the host restarts with its preview site on 127.0.0.1, another
#      site than the admin's localhost (crossSiteFlow: the page, the unpublished image and an edit through partitioned
#      cookies); screenshots in artifacts/admin-shots/m14-a/. E2E_ONLY=m14a (passed through) skips the earlier tours.
#  10. Since M14-B (m14bFlow): the media library (thumbnails of published and unpublished images, a focal point crop,
#      search by alt text, the list), two files dropped on it with the upload throttled (progress shown, one refused by
#      the core with its reason), the focal point moved by keyboard and saved, the video and audio players (a WAV
#      sought near the end with a ranged 206, a WebM recorded in the page, an unplayable AVI saying so), where used, the
#      asset picker's thumbnails, Ctrl-K search and a pasted path opening its page, a delete warning for unpublished
#      pages under a section and the deleted list's count, phone width; axe and CSP on each, screenshots in
#      artifacts/admin-shots/m14-b/. E2E_ONLY=m14b skips the other milestones' flows.
#  11. Since M15-A (m15aFlow): a changeset created from the list and worked in, an entry added with the picker from the
#      shared view and another removed, scheduled at 09:00 in New York (shown in the browser's Oslo time too) and
#      unscheduled, published after a dry run with its confirm token; an agent's changeset reviewed, worked in and edited,
#      approved with a step-up, its approval dropped live by the agent's next edit, approved again and published; approval
#      asked for from the shared draft of a tag (the host needs approval for tags: Aronia:Approvals:Types), given, and the
#      tag published; several pages published together from the publish dialog in one publish (one with a problem unticked first, new pages with
#      the sections above them, the settings with the journal they require), and one scheduled; shared-draft-only entries marked in the library and the tree in a changeset and added there; the
#      changeset page in Norwegian (dark) and at phone width; axe and CSP on each, screenshots in
#      artifacts/admin-shots/m15-a/. E2E_ONLY=m15a skips the other milestones' flows.
#  12. Since M15-B (m15bFlow): People (the list in English and Norwegian, light and dark, and at phone width; Nora
#      invited in Norwegian as an editor; Kari's roles set with her configured editor role read-only; Ola's own
#      administrator role refused by the core; Kari disabled after the dry run's count and enabled; inviting, setting roles
#      and enabling ask Ola to confirm it's her, and she comes back to the form as she left it); the whole way in
#      Norwegian as Nora (her invitation's language in an English browser: a passkey, a changeset, a page made in the
#      tree and edited beside the preview, an upload, the diff with the file's details, review requested), approved
#      with a step-up and published by Ola; the schedule's zone names; the accessibility sweep (keyboard only with focus
#      shown, kept in dialogs and returned; reflow at 320 and 640 px; reduced motion; axe's WCAG 2.2 target size on
#      these pages). Then the host restarts with Aronia:Approvals:FourEyes (fourEyesFlow): Ola can't approve what she
#      wrote, Kari signs in from an invitation and approves it, Ola publishes; an agent's changeset is approved by Ola
#      and published. Screenshots in artifacts/admin-shots/m15-b/. E2E_ONLY=m15b skips the other milestones' flows.
#  11. The screenshot tour (step 5's) is the frame, since the redesign's A1 the panel and the bar: the address and the
#      working-in switch with the bar's changeset edge, the panel over the page on a phone, and
#      the Content section's tree (also framed in a changeset) and a type list; saved to artifacts/admin-shots/m16/.
#      E2E_ONLY=m16 runs the tour alone after the main pass. Since M16-C the entry editor (its page, drawer and menu), and since
#      M16-D the rest (a changeset's Schedule and Publish dialogs, the schema plan, the media library with an upload,
#      an asset's form, the asset picker, People with its invitation dialog, Connections, and the host's own pages as
#      host-…: sign-in, recovery, the device page, an invitation, step-up, the email), at phone width too.
#  12. Since M17-A (scripts/admin-shots.mjs stegaFlow): stega marks in the preview pane. The article's author card, which
#      the sample front end doesn't mark with editable(), is a region from its text's mark: hovered it is outlined,
#      clicked it opens the author with Name focused, and Name focused outlines it on the article; the published site and
#      a preview tab of its own carry no marks; marked-response.txt holds a marked resolve read beside the unmarked one.
#      Screenshots in artifacts/admin-shots/m17-a/. E2E_ONLY=m17a skips the other milestones' flows (and the restarts
#      for the cross-site and four-eyes phases, which run only in a full pass or for m14a and m15b).
#  13. Since M17-B (scripts/admin-shots.mjs pageFollowsFlow): the page follows the form. Typing in the article's Heading
#      changes the pane's page while the autosave's write is held back (the request is intercepted), then the write lands
#      and the refreshed page agrees; again in Norwegian and dark. Screenshots in
#      artifacts/admin-shots/m17-b/. E2E_ONLY=m17b skips the other milestones' flows.
#  14. Since M17-C (scripts/admin-shots.mjs pageEditFlow): editing on the page. The article's heading is double-clicked
#      in the pane and typed into there while the form's Heading row is marked and follows; Enter commits and the
#      draft, the refreshed page and the form agree; the summary is edited and committed with Ctrl+Enter; Escape cancels;
#      again in Norwegian and dark. Screenshots in artifacts/admin-shots/m17-c/. E2E_ONLY=m17c skips the other flows.
#  15. Since M18-C (scripts/admin-shots.mjs m18cFlow): the System section. A webhook made in the form for entry events with its documents filtered by where and
#      narrowed by select (an unknown field refused by the dry run under the filter), the secret shown once, an article's
#      publish delivered to a receiver on loopback and redelivered from the list, a job with input refused and then run,
#      a destructive job (versions.prune) run after stepping up and coming back, the sample's demonstration handler's
#      parked event replayed (the host runs with Example__Reactions__Enabled; the handler fails while a flag file
#      exists); Norwegian and dark, phone width and 320 px. Screenshots in artifacts/admin-shots/m18-c/. E2E_ONLY=m18c.
#  16. Since M20-D (m20dFlow): who may read a page. A published section made members-only in a changeset from the editor's
#      Details tab (a narrowing, applied after its dry run) and marked as changed there; the tree in the changeset locks
#      it and the three pages under it; the changeset's page shows the change as its own row; published, a visitor is
#      refused. Made public again in another changeset: the editor asks first ("This makes 4 pages readable by
#      everyone") and the reviewer's page highlights the widening, in English and Norwegian (dark); a members-only image
#      marked in the media library with its thumbnail. Screenshots in artifacts/admin-shots/m20-d/. E2E_ONLY=m20d.
#  17. Since M21-B (scripts/admin-shots.mjs m21bFlow): grant limits. Liv invited from People as an author under one
#      section (the limited grant chosen in the dialog, the list saying where it applies); signed in, her page tree
#      says why part of it is read-only and marks every page outside her section Read-only (no drag handle, no changes
#      in its menu), New places a page only under her section, the editor opens a page outside it read-only with the
#      reason and takes no lease, her section's page is editable; dark. Then, as an editor of one site, a changeset with a
#      page she can't read. Screenshots in artifacts/admin-shots/m21-b/. E2E_ONLY=m21b.
#  18. Since M22-A (scripts/admin-shots.mjs m22aFlow): a page by its address (/admin/preview) on the stage. A changeset's
#      Preview opens its page's entry in Browse, in the changeset; a link followed in the frame opens its page's entry, Back
#      returns; the heading edited on the page goes into the changeset's draft; a heading changed elsewhere is edited on the
#      page without a conflict; a refused edit is asked about by a link followed and by closing the tab, and saved with Try
#      again; an address without an entry shows, and the bar says so; an old full-screen link in Norwegian and dark at phone
#      width. Screenshots in artifacts/admin-shots/m22-a/. E2E_ONLY=m22a.
#  19. Since M22-B (scripts/admin-shots.mjs m22bFlow): the admin assistant. The host again with a model: the scripted
#      one (scripts/assistant-model.mjs, OpenAI's protocol on loopback). The Assistant tab opened beside the
#      editor, a request streamed with its tool rows into the conversation's changeset (the shared draft untouched), the
#      offer to work in it and the form following, a delete asked first (the card with the dry run) and applied, the
#      conversation kept across a reload, the changeset's page from its card, Norwegian and dark, the panel on a phone, and
#      New conversation abandoning the changeset. Screenshots in artifacts/admin-shots/m22-b/. E2E_ONLY=m22b.
#      A real model instead: ARONIA_E2E_ADMIN_ASSISTANT_{ENDPOINT,MODEL,KEY} (OpenAI's protocol; private networks allowed,
#      for a model on loopback), screenshots in artifacts/admin-shots/m22-b-live/. Keep those values in the environment.
#  20. Since M22-C (scripts/admin-shots.mjs m22Flow, in the same phase): the assistant pointing at the page on the stage.
#      Point and the heading clicked as a chip, "make it shorter", the offer to work in the conversation's changeset taken and
#      the page's heading changed there (the shared draft untouched); Norwegian and dark, and the phone, where the panel is
#      one line while pointing.
#      Screenshots in artifacts/admin-shots/m22-c/ (m22-c-live/ with a real model). E2E_ONLY=m22.
#      And the admin on a phone (phoneFlow): a writer's jobs by touch with a simulated keyboard, 390 and 320 px and on its
#      side. Screenshots in artifacts/admin-shots/phone/. E2E_ONLY=phone.
#  21. Since M23 (scripts/admin-shots.mjs m23Flow, in the main pass): the page's fields opened over the page on the stage.
#      On a desktop: the lead image double-clicked opens its field beside it (its outline measured), the popover
#      following as the page scrolls, another region on one click, formatted text saved from it, Escape asking (Keep,
#      Undo, going on), Undo beside a second writer (in the same item, and the same text), the
#      question over what isn't finished, an Escape that only closes a menu, a list item widened to its list, a dialog where there is no
#      room, an entry someone else has open read-only. All fields at the open field, the frame the same. On a phone, by touch: the drawer, one tap to another
#      field, a simulated on-screen keyboard, the handle tapped and dragged, a swipe down, a link selected before it is
#      followed; a phone on its side; Norwegian and dark. Screenshots in artifacts/admin-shots/m23/. E2E_ONLY=m23.
#  22. Since M24-A2 (scripts/admin-shots.mjs m24Flow, in the main pass): an open changeset reviewed on its pages. An old
#      link to its compare route leads to the review, Before and After loaded on slots of their own with overlays that compare, the changed regions
#      outlined in both, a wheel over After scrolling Before along, wheels over either frame keeping the heading or
#      paragraph both pages share at the reference line within 4 px (After longer in the middle), picking the author
#      bringing its card into view in both, a Reviewed tick kept across a reload and cleared by an edit, Approve… from the
#      bar through the step-up page back to the review; on a phone, one side at a time at a phone's width, the panel one
#      press away and closed by picking the author there, F for the other side, Norwegian and dark. Since M24-B2 a changeset plans.apply
#      published, with the article published again since: its review's list, both frames at the versions it replaced and
#      published, outlines, the changed-again note, the placeholders of a page it made and one it took down, Checked, and
#      Norwegian and dark. Since M24-C an edit inside a paragraph diffed inline in the text view, with no page loaded for
#      it, and Home's Recently published with Compare. Screenshots in artifacts/admin-shots/m24/
#      (m24c-*). E2E_ONLY=m24.
#  23. Several sites (scripts/admin-shots.mjs multisiteFlow, in the main pass): the sample's Example and Docs. The switcher
#      lists All sites and both, each with its mark (its favicon, else its letters; on the cards and chips too, with no
#      CSP violation); each site's tree, Content index and palette's New … are its own (a guide only in Docs, an
#      article only in Example); the shared author is labelled Shared; the editor previews each site's page at its own
#      preview address (Docs' on 127.0.0.1); the Changesets list follows the site; a guide made in a changeset in Docs is
#      published from its page; Norwegian and dark. Screenshots in artifacts/admin-shots/multisite/. E2E_ONLY=multisite.
#  24. Write mode (scripts/admin-shots.mjs writemodeFlow, in the main pass): a new article (a [WriteMode] type) opens as one
#      document; the heading, Enter to the summary, Enter to the text; / for a heading; /ban adds a banner to Sections
#      from the text and Escape goes back; the Author and Published on chips; published from the bar; Browse and Edit across
#      a reload and Back; Norwegian and dark, phone. The earlier flows read a model without write mode (watch in
#      admin-shots.mjs): they are about the page and the form beside it. Screenshots in artifacts/admin-shots/writemode/.
#      E2E_ONLY=writemode.
#  25. Statistics (scripts/admin-shots.mjs statisticsFlow, in the main pass): the host counts (Aronia:Statistics:Enabled, off
#      in development by default), and the flow posts counts to its collect endpoint with a token that may only collect:
#      how to begin before any; To do, with one finding dismissed and brought back; a page started from a search and a
#      redirect from an address that leads nowhere, off the list once published; Pages with a page's numbers and chart by
#      keyboard and as a table; Searches, Missing pages and Sources; Home's Worth a look, the editor's Details and
#      Unpublish; All sites; long terms and addresses; Norwegian and dark, phone and 320 px. Screenshots in
#      artifacts/admin-shots/statistics/. E2E_ONLY=statistics.
#  26. Redirects (scripts/admin-shots.mjs redirectsFlow, in the main pass): a renamed page's old address beside the redirects
#      people made; an address followed step by step, with a chain pointed out; a redirect made from an address that leads
#      nowhere, to a page from the picker, published there and followed by the site; the filters, delete and restore; Norwegian
#      and dark, phone and 320 px. Screenshots in artifacts/admin-shots/redirects/. E2E_ONLY=redirects.
#  27. Field hints (issue #239, scripts/admin-shots.mjs hintsFlow, in the main pass): an article whose draft fields are
#      empty shows its placeholders on the page; a click focuses Heading, a double-click edits it in place from empty
#      (Escape restores the hint, typing saves and hides it, clearing restores it), a rich-text hint focuses its field;
#      Norwegian and dark, phone; comparison frames hide the hints they carry and published pages
#      carry none. Screenshots in artifacts/admin-shots/hints/. E2E_ONLY=hints.
#  28. Issue #741 (scripts/admin-shots.mjs firstClickFlow): one real mouse click at the centre and near the bottom edge
#      of a control in a field shared by all languages, on a Norwegian entry, opens it: nothing moves on focus, and the
#      short hint in the field's head stays on one line over nothing. The drawer's form (Choose… and the Tags Add… below
#      it) and write mode with and without a lead image (the shared hero place, a chip's Choose… and Done), each on a
#      desktop and a phone. Screenshots in artifacts/admin-shots/first-click/. E2E_ONLY=first-click.
#  29. Writing (scripts/admin-shots.mjs stageFlow): with a mouse on a desktop and
#      by touch at 390 x 844, words chosen and linked in the link picker with nothing typed into the text, Bold on
#      chosen words and for the next ones, a link that stays on its words through edits and undo, a paragraph split and
#      undone, four paragraphs pasted, where a link leads, changed and removed, the caret back however the picker closes,
#      the toolbar's targets; Norwegian and dark; yesterday's page opened from Today with the caret at its end, and approval
#      asked for with the page still on the stage and in Today; a heading typed on the page whose address follows it. Screenshots in artifacts/admin-shots/stage/. E2E_ONLY=stage.
#  30. A first week (scripts/admin-shots.mjs weekFlow): a writer who may not publish and her editor, from their invitations. The
#      button after the passkey opens the admin; + under the page articles are listed at makes an article; Check for problems
#      names what is missing; approval asked for, sent back on a phone, found in Today, asked for again; published with a link
#      to the page on the site; a page scheduled, and the next edit saved in the shared draft. Screenshots in
#      artifacts/admin-shots/week/. E2E_ONLY=week.
#  31. A second review (scripts/admin-shots.mjs reviewAgainFlow): an article made in a changeset on its page, with nothing before;
#      the changeset sent back, one sentence changed, and that sentence alone in the next review, then everything with it
#      marked. Screenshots in artifacts/admin-shots/review-again/. E2E_ONLY=review-again.
#  32. No work left behind (scripts/admin-shots.mjs keptFlow), on a desktop and by touch: a picture uploaded into a published
#      article goes live with it, and what will be missing is said when it is left out. Screenshots in
#      artifacts/admin-shots/kept/. E2E_ONLY=kept.
#  33. When a page is on the site (scripts/admin-shots.mjs endTimesFlow): a page that was never published gets the time it goes live and the
#      time it is taken off in one dialog, one is changed and the other cancelled, and brought near, it goes live and is gone. An end
#      time refused by name on a live page, and newer changes taken into what is scheduled. Screenshots in
#      artifacts/admin-shots/end-times/. E2E_ONLY=end-times.
#  34. An extension's editor and section (scripts/admin-shots.mjs extensionsFlow): the opening hours of samples/Example.OpeningHoursEditor,
#      set by keyboard, copied to other days, saved and there after a reload; the core's problem at its day; undone over the page;
#      read-only; loading without moving the form; the built-in editor when the script is missing or throws; then the section at
#      /admin/opening-hours in the panel, Find and the trail, its two linked pages, an address with search, its loading and
#      failure pages in English and German, light and dark, on a desktop and at 320 px, and a section whose change count rises
#      when an entry is published, then one that makes a redirect through the admin's New redirect dialog with its counted
#      address written encoded as from; a refused New entry whose Create shows a spinner, keeps the focus and closes with
#      Escape; a refused New redirect that sends one create for a second press and Enter, keeps the focus on its submit
#      button and closes with Escape; and Enter in a New page title whose read fails returning the focus to Open, where
#      Escape closes it. Screenshots in artifacts/admin-shots/extensions/. E2E_ONLY=extensions.
#  35. Comments (scripts/admin-shots.mjs commentsFlow): words selected on the sample site's page and commented on, answered, marked
#      fixed in a changeset through the API and shown so without a reload, and resolved when it is published; the marker, a
#      double-click's two offers and the keys; the list and the thread's sheet on a phone in Norwegian and dark. Screenshots in
#      artifacts/admin-shots/comments/. E2E_ONLY=comments.
#
# ARONIA_E2E_ADMIN_SHARD=<part> runs one part of all that: the flows E2E_PARTS names in scripts/admin-shots.mjs (printed by
# `node scripts/admin-shots.mjs --parts`), with a host, a database and a work folder (artifacts/e2e-admin/<part>) of its own.
# Every flow is in exactly one part, which the run checks. A part signs in and seeds, then runs only its flows (the
# entry editor's too where they need its article, as set-up) and the restarts they need. Parts run at the same time when
# each gets its own ARONIA_E2E_ADMIN_{PG,CMS,OIDC,WEB,MODEL}_PORT. It can't be used with E2E_ONLY.
# ARONIA_E2E_PREBUILT=1 says the tree is built already (dotnet build, pnpm install, pnpm build): the sample host and front
# end aren't built here, so runs at the same time write nothing into shared folders.
#
# Playwright (playwright-core) and its headless Chromium are installed once into ARONIA_E2E_ADMIN_PLAYWRIGHT (default
# ${XDG_CACHE_HOME:-~/.cache}/aronia/playwright), never into the repository or globally. Everything the script starts is
# stopped and removed on exit (by PID, in a uniquely named container); it changes no tracked file. It builds the sample
# front end (`pnpm build` must have built the packages first). Ports: ARONIA_E2E_ADMIN_{PG,CMS,OIDC,WEB}_PORT. Screenshots land in artifacts/e2e-admin/shots, artifacts/admin-shots/m16
# (the admin's pages), artifacts/admin-shots/m12-a (the entry editor) and artifacts/admin-shots/m12-b (M12-B, and the
# host's sign-in, invitation and step-up pages and an email).
# ARONIA_E2E_STORAGE=sqlite runs the host on a SQLite file in artifacts/e2e-admin/db instead of Postgres, without a container.
# ARONIA_E2E_ADMIN_KEEP=1 leaves the host running after a pass (the tour again: E2E_HOST=… node scripts/admin-shots.mjs
# <playwright dir> artifacts/e2e-admin) until the script is interrupted.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
SHARD="${ARONIA_E2E_ADMIN_SHARD:-}"
# The part's flows; node checks the table (every flow in exactly one part) as it prints them.
SHARD_FLOWS=""
if [[ -n "$SHARD" ]]; then
  [[ -z "${E2E_ONLY:-}" ]] || { echo "ARONIA_E2E_ADMIN_SHARD and E2E_ONLY can't be used together" >&2; exit 1; }
  SHARD_FLOWS="$(node "$ROOT/scripts/admin-shots.mjs" --flows "$SHARD")"
  SHARD_FLOWS=" ${SHARD_FLOWS//$'\n'/ } "
fi
PG_PORT="${ARONIA_E2E_ADMIN_PG_PORT:-55434}"
CMS_PORT="${ARONIA_E2E_ADMIN_CMS_PORT:-5184}"
OIDC_PORT="${ARONIA_E2E_ADMIN_OIDC_PORT:-3291}"
WEB_PORT="${ARONIA_E2E_ADMIN_WEB_PORT:-3292}"
MODEL_PORT="${ARONIA_E2E_ADMIN_MODEL_PORT:-3293}"
PLAYWRIGHT="${ARONIA_E2E_ADMIN_PLAYWRIGHT:-${XDG_CACHE_HOME:-$HOME/.cache}/aronia/playwright}"
PLAYWRIGHT_VERSION="1.65.0"
STEP_UP_SECONDS=20
CONTAINER="aronia-e2e-admin-pg-$$"
WORK="$ROOT/artifacts/e2e-admin${SHARD:+/$SHARD}"
CMS="http://localhost:$CMS_PORT"
OIDC="http://127.0.0.1:$OIDC_PORT"
# The preview site on localhost too: the same site as the host, as a front end beside its CMS usually is.
WEB="http://localhost:$WEB_PORT"
# The help centre's (the docs site's) preview address: the same front end by another name.
WEB_DOCS="http://127.0.0.1:$WEB_PORT"
DEV_TOKEN="aru_dev_local_example_token"
STORAGE="${ARONIA_E2E_STORAGE:-postgres}"
CONTAINER_CLI="$(command -v podman || command -v docker || true)"
CONNECTION="Host=127.0.0.1;Port=$PG_PORT;Database=aronia_e2e;Username=postgres;Password=postgres"
[[ "$STORAGE" == sqlite ]] && CONNECTION="Data Source=$WORK/db/aronia.db"
# The sample host, built here; ARONIA_E2E_HOST_BINARY names a published one to run instead (scripts/e2e-aot.sh does).
HOST_COMMAND=(dotnet run --no-build --no-launch-profile --)
[[ -n "${ARONIA_E2E_HOST_BINARY:-}" ]] && HOST_COMMAND=("$ARONIA_E2E_HOST_BINARY")
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_NOLOGO=1

CMS_PID=""
OIDC_PID=""
WEB_PID=""
MODEL_PID=""
step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }
# Whether a later phase runs (its flow, then the milestones E2E_ONLY names it by): always in a full pass; in a part, when
# the part has the flow; with E2E_ONLY, only for the milestones named.
phase_runs() {
  local flow="$1"
  shift
  if [[ -n "$SHARD" ]]; then [[ "$SHARD_FLOWS" == *" $flow "* ]]; return; fi
  [[ -z "${E2E_ONLY:-}" ]] || [[ " $* " == *" $E2E_ONLY "* ]]
}
json() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const $=JSON.parse(s);const v=eval(process.argv[1]);console.log(typeof v==="string"?v:JSON.stringify(v));})' "$@"; }

cleanup() {
  local status=$?
  set +e
  [[ -n "$CMS_PID" ]] && kill "$CMS_PID" 2>/dev/null && wait "$CMS_PID" 2>/dev/null
  [[ -n "$OIDC_PID" ]] && kill "$OIDC_PID" 2>/dev/null && wait "$OIDC_PID" 2>/dev/null
  [[ -n "$WEB_PID" ]] && kill "$WEB_PID" 2>/dev/null && wait "$WEB_PID" 2>/dev/null
  [[ -n "$MODEL_PID" ]] && kill "$MODEL_PID" 2>/dev/null && wait "$MODEL_PID" 2>/dev/null
  [[ "$STORAGE" == sqlite ]] || "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  [[ $status -ne 0 ]] && echo "Logs and screenshots are in $WORK (cms.log, oidc.log, web.log, browser.log, shots/)." >&2
  exit $status
}
trap cleanup EXIT INT TERM

if [[ -n "$SHARD" ]]; then
  rm -rf "$WORK"
elif [[ -d "$WORK" ]]; then
  # A part's folder stays: one may be running beside this.
  PART_NAMES=" $(node "$ROOT/scripts/admin-shots.mjs" --parts | tr '\n' ' ')"
  for entry in "$WORK"/* "$WORK"/.[!.]*; do
    if [[ -e "$entry" && "$PART_NAMES" != *" ${entry##*/} "* ]]; then rm -rf "$entry"; fi
  done
fi
mkdir -p "$WORK/mail"
cd "$ROOT"

step "Playwright and headless Chromium ($PLAYWRIGHT)"
e2e_playwright "$PLAYWRIGHT" "$PLAYWRIGHT_VERSION" >"$WORK/playwright-install.log" 2>&1 || { cat "$WORK/playwright-install.log" >&2; fail "installing Playwright failed"; }
export PLAYWRIGHT_BROWSERS_PATH="$PLAYWRIGHT/browsers"
ok "playwright-core $PLAYWRIGHT_VERSION with headless Chromium"

step "The database ($STORAGE), the fake OIDC provider, the sample host and its front end"
[[ "$STORAGE" == sqlite ]] || "$CONTAINER_CLI" run -d --name "$CONTAINER" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_e2e --memory "${ARONIA_E2E_ADMIN_PG_MEMORY:-2g}" -p "127.0.0.1:$PG_PORT:5432" docker.io/library/postgres:18 >/dev/null
node scripts/mcp-claude.mjs oidc "$OIDC_PORT" >"$WORK/oidc.log" 2>&1 &
OIDC_PID=$!
if [[ -z "${ARONIA_E2E_HOST_BINARY:-}" ]] && ! prebuilt; then
  build_retry "$ROOT" "$WORK/build.log" dotnet build samples/Example.Cms -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/build.log" >&2; fail "the sample host didn't build"; }
fi
if ! prebuilt; then
  pnpm --filter example-web build >"$WORK/web-build.log" 2>&1 || { cat "$WORK/web-build.log" >&2; fail "the sample front end didn't build"; }
else
  require_built samples/web/dist/server/server.js
  [[ -n "${ARONIA_E2E_HOST_BINARY:-}" ]] || require_built samples/Example.Cms/bin/Debug/net10.0/Example.Cms.dll
fi
[[ "$STORAGE" == sqlite ]] || for _ in $(seq 1 60); do "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_e2e >/dev/null 2>&1 && break; sleep 0.5; done
HOST_ENV=(
  ASPNETCORE_ENVIRONMENT=Development "ASPNETCORE_URLS=$CMS"
  "ConnectionStrings__aronia=$CONNECTION" "Aronia__Authoring__DevelopmentToken=$DEV_TOKEN"
  "Aronia__Identity__Oidc__Authority=$OIDC" Aronia__Identity__Oidc__ClientId=aronia-host Aronia__Identity__Oidc__RequireHttpsMetadata=false "Aronia__Identity__Oidc__DisplayName=Example Login"
  "Aronia__Access__Grants__kari__User=kari@example.com" "Aronia__Access__Grants__kari__Roles__0=editor" "Blobs__Root=$WORK/blobs" "Aronia__Email__Directory=$WORK/mail"
  Aronia__Approvals__AgentChangesets=true "Aronia__Approvals__StepUpWindow=00:00:$STEP_UP_SECONDS"
  # Tags need a person's approval to publish (no earlier flow publishes one): M15-A's Request review from the shared draft.
  Aronia__Approvals__Types__0=tag
  # The sample's sites preview at the front end (its origin; the host adds the standard route). One front end
  # serves both: a preview token names its site, so the help centre needs no host name of its own. It previews on
  # 127.0.0.1 all the same, so each site's preview address is its own (multisiteFlow checks the pane opens each there).
  "Aronia__Sites__main__PreviewUrl=$WEB" "Aronia__Sites__docs__PreviewUrl=$WEB_DOCS"
  # Asset URLs point at the host (the sample front end doesn't proxy /api), so the preview's images load from it.
  "Aronia__Media__BaseUrl=$CMS"
  # M18-C: the sample's demonstration handler (it fails while the flag file exists) and job with input.
  Example__Reactions__Enabled=true "Example__Reactions__FailWhile=$WORK/demo-fail.flag"
  # Statistics counts in development only when told to; flushed each second, so what the flow posts soon shows.
  Aronia__Statistics__Enabled=true Aronia__Statistics__FlushInterval=00:00:01
)
# Kari (an editor by configuration) writes a changeset and asks Ola to review it: her token from the host's bootstrap.
KARI_TOKEN="$(cd samples/Example.Cms && env "${HOST_ENV[@]}" "${HOST_COMMAND[@]}" bootstrap-token kari@example.com "Kari's laptop" content:read content:write 2>"$WORK/bootstrap.log" | tail -1)"
[[ "$KARI_TOKEN" == aru_* ]] || { cat "$WORK/bootstrap.log" >&2; fail "bootstrap-token didn't print a token for kari@example.com"; }
(
  cd samples/Example.Cms
  exec env "${HOST_ENV[@]}" "${HOST_COMMAND[@]}"
) >"$WORK/cms.log" 2>&1 &
CMS_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$CMS_PID" 2>/dev/null || { tail -30 "$WORK/cms.log" >&2; fail "the host exited"; }; sleep 0.5; done
curl -fsS -o /dev/null "$CMS/health/ready" || fail "the host didn't become ready"
curl -fsS "$CMS/admin/" | grep -q '<div id="root">' || fail "the host doesn't serve the review UI at /admin"
ok "the host is ready at $CMS and serves the review UI at $CMS/admin/"
CSP_HEADER="$(curl -fsS -D - -o /dev/null "$CMS/admin/" | tr -d '\r' | grep -i '^content-security-policy:')"
for origin in "$WEB" "$WEB_DOCS"; do
  grep -qiE "frame-src [^;]*$origin( |;|$)" <<<"$CSP_HEADER" || fail "the admin's CSP doesn't allow framing the preview site $origin: $CSP_HEADER"
done
(
  cd samples/web
  NODE_ENV=production ARONIA_URL="$CMS" exec node node_modules/srvx/bin/srvx.mjs serve --prod --entry ./dist/server/server.js \
    --static ../client --port "$WEB_PORT" --host 127.0.0.1
) >"$WORK/web.log" 2>&1 &
WEB_PID=$!
for _ in $(seq 1 60); do curl -fsS -o /dev/null "http://127.0.0.1:$WEB_PORT/__aronia/preview?path=/" 2>/dev/null && break; kill -0 "$WEB_PID" 2>/dev/null || { tail -30 "$WORK/web.log" >&2; fail "the front end exited"; }; sleep 0.5; done
curl -fsS -o /dev/null "http://127.0.0.1:$WEB_PORT/__aronia/preview?path=/" || fail "the front end didn't start"
ok "the sample front end is the preview site at $WEB (and the docs site's at $WEB_DOCS); the admin's CSP frames them"

step "A published front page, and Ola invited"
HOME_ID="$(curl -fsS -X POST "$CMS/api/authoring/v1/entries" -H "Authorization: Bearer $DEV_TOKEN" -H 'Content-Type: application/json' \
  --data '{"type":"landingPage","site":"main","fields":{"slug":"home","heading":"Welcome","body":{"$markdown":"The old text."}}}' | json '$.entry.id')"
curl -fsS -o /dev/null -X POST "$CMS/api/authoring/v1/entries/$HOME_ID/publish" -H "Authorization: Bearer $DEV_TOKEN" -H 'Content-Type: application/json' --data '{}'
curl -fsS -o /dev/null -X POST "$CMS/api/authoring/v1/users" -H "Authorization: Bearer $DEV_TOKEN" -H 'Content-Type: application/json' \
  --data '{"email":"ola@example.com","name":"Ola Nordmann","roles":["admin"]}'
INVITATION=""
for _ in $(seq 1 40); do INVITATION="$(grep -rhoE "$CMS/auth/invitation\?token=[A-Za-z0-9_-]+" "$WORK/mail" 2>/dev/null | head -1 || true)"; [[ -n "$INVITATION" ]] && break; sleep 0.25; done
[[ -n "$INVITATION" ]] || fail "no invitation email for ola@example.com in $WORK/mail"
ok "the front page $HOME_ID is published; ola@example.com is invited"

step "Claude edits the front page through /mcp and asks for a review"
node scripts/mcp-claude.mjs claude "$CMS" "$OIDC" >"$WORK/claude.json" 2> >(sed 's/^/  claude: /' >&2)
CHANGESET="$(tail -1 "$WORK/claude.json" | json '$.changeset')"
APPROVAL="$(tail -1 "$WORK/claude.json" | json '$.approvalUrl')"
[[ "$APPROVAL" == "$CMS/admin/changesets/$CHANGESET" ]] || fail "request_review didn't return the approval page: $APPROVAL"
ok "Claude asked for a review: $APPROVAL"

step "Ola reviews and approves in the browser"
USER_TOKEN="$(curl -fsS -X POST "$CMS/api/authoring/v1/auth/local" -H 'Content-Type: application/json' --data '{"client":"e2e-admin"}' | json '$.secret')"
E2E_HOST="$CMS" E2E_INVITATION="$INVITATION" E2E_APPROVAL="$APPROVAL" E2E_CHANGESET="$CHANGESET" E2E_DEV_TOKEN="$DEV_TOKEN" E2E_USER_TOKEN="$USER_TOKEN" \
  E2E_KARI_TOKEN="$KARI_TOKEN" E2E_STEP_UP_SECONDS="$STEP_UP_SECONDS" E2E_PREVIEW_SITE="$WEB" E2E_DEMO_FLAG="$WORK/demo-fail.flag" node scripts/admin-e2e.mjs "$PLAYWRIGHT" "$WORK" 2> >(tee "$WORK/browser.log" >&2) || fail "the browser run failed"

if phase_runs cross-site m14a; then
step "The preview on another site: 127.0.0.1 framed by localhost"
kill "$CMS_PID" 2>/dev/null; wait "$CMS_PID" 2>/dev/null || true
CMS_PID=""
# The same front end by another host name: another site than the admin's (localhost), so the preview's cookies are
# third-party in the frame (Secure, SameSite=None, Partitioned; Chromium treats http://127.0.0.1 as secure).
WEB_CROSS="http://127.0.0.1:$WEB_PORT"
(
  cd samples/Example.Cms
  exec env "${HOST_ENV[@]}" "Aronia__Sites__main__PreviewUrl=$WEB_CROSS" "Aronia__Sites__docs__PreviewUrl=$WEB_CROSS" "${HOST_COMMAND[@]}"
) >"$WORK/cms-cross-site.log" 2>&1 &
CMS_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$CMS_PID" 2>/dev/null || { tail -30 "$WORK/cms-cross-site.log" >&2; fail "the host exited"; }; sleep 0.5; done
grep -qi "^content-security-policy:.*frame-src $WEB_CROSS" <(curl -fsS -D - -o /dev/null "$CMS/admin/") || fail "the admin's CSP doesn't frame $WEB_CROSS after the restart"
E2E_PHASE=cross-site E2E_HOST="$CMS" E2E_INVITATION="$INVITATION" E2E_APPROVAL="$APPROVAL" E2E_CHANGESET="$CHANGESET" E2E_DEV_TOKEN="$DEV_TOKEN" E2E_USER_TOKEN="$USER_TOKEN" \
  E2E_KARI_TOKEN="$KARI_TOKEN" E2E_STEP_UP_SECONDS="$STEP_UP_SECONDS" E2E_PREVIEW_SITE="$WEB_CROSS" node scripts/admin-e2e.mjs "$PLAYWRIGHT" "$WORK" 2> >(tee "$WORK/browser-cross-site.log" >&2) || fail "the cross-site preview run failed"
fi

if phase_runs four-eyes m15b; then
step "Four-eyes: the host again with Aronia:Approvals:FourEyes"
kill "$CMS_PID" 2>/dev/null; wait "$CMS_PID" 2>/dev/null || true
CMS_PID=""
(
  cd samples/Example.Cms
  exec env "${HOST_ENV[@]}" Aronia__Approvals__FourEyes=true "${HOST_COMMAND[@]}"
) >"$WORK/cms-four-eyes.log" 2>&1 &
CMS_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$CMS_PID" 2>/dev/null || { tail -30 "$WORK/cms-four-eyes.log" >&2; fail "the host exited"; }; sleep 0.5; done
E2E_PHASE=four-eyes E2E_HOST="$CMS" E2E_INVITATION="$INVITATION" E2E_APPROVAL="$APPROVAL" E2E_CHANGESET="$CHANGESET" E2E_DEV_TOKEN="$DEV_TOKEN" E2E_USER_TOKEN="$USER_TOKEN" \
  E2E_KARI_TOKEN="$KARI_TOKEN" E2E_STEP_UP_SECONDS="$STEP_UP_SECONDS" E2E_PREVIEW_SITE="$WEB" node scripts/admin-e2e.mjs "$PLAYWRIGHT" "$WORK" 2> >(tee "$WORK/browser-four-eyes.log" >&2) || fail "the four-eyes run failed"
fi

if phase_runs m22b m22b m22 || phase_runs m22 m22b m22 || phase_runs phone phone; then
step "The assistant: the host again with a model"
kill "$CMS_PID" 2>/dev/null; wait "$CMS_PID" 2>/dev/null || true
CMS_PID=""
if [[ -n "${ARONIA_E2E_ADMIN_ASSISTANT_ENDPOINT:-}" ]]; then
  ASSISTANT_LIVE=1
  MODEL_ENV=(
    "Aronia__Assistant__Models__default__Endpoint=$ARONIA_E2E_ADMIN_ASSISTANT_ENDPOINT"
    "Aronia__Assistant__Models__default__Model=${ARONIA_E2E_ADMIN_ASSISTANT_MODEL:?set the model name}"
    "Aronia__Assistant__Models__default__ApiKey=${ARONIA_E2E_ADMIN_ASSISTANT_KEY:-none}"
  )
else
  ASSISTANT_LIVE=0
  node scripts/assistant-model.mjs "$MODEL_PORT" >"$WORK/model.log" 2>&1 &
  MODEL_PID=$!
  for _ in $(seq 1 40); do curl -fsS -o /dev/null "http://127.0.0.1:$MODEL_PORT/health" 2>/dev/null && break; sleep 0.25; done
  MODEL_ENV=("Aronia__Assistant__Models__default__Endpoint=http://127.0.0.1:$MODEL_PORT/v1" Aronia__Assistant__Models__default__Model=scripted Aronia__Assistant__Models__default__ApiKey=scripted)
fi
(
  cd samples/Example.Cms
  exec env "${HOST_ENV[@]}" "${MODEL_ENV[@]}" Aronia__Assistant__Models__default__Protocol=openai Aronia__Assistant__Models__default__AllowPrivateNetwork=true \
    Aronia__Assistant__DailyBudget=5000000 "${HOST_COMMAND[@]}"
) >"$WORK/cms-assistant.log" 2>&1 &
CMS_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$CMS_PID" 2>/dev/null || { tail -30 "$WORK/cms-assistant.log" >&2; fail "the host exited"; }; sleep 0.5; done
E2E_PHASE=assistant E2E_ASSISTANT_LIVE="$ASSISTANT_LIVE" E2E_HOST="$CMS" E2E_INVITATION="$INVITATION" E2E_APPROVAL="$APPROVAL" E2E_CHANGESET="$CHANGESET" E2E_DEV_TOKEN="$DEV_TOKEN" E2E_USER_TOKEN="$USER_TOKEN" \
  E2E_KARI_TOKEN="$KARI_TOKEN" E2E_STEP_UP_SECONDS="$STEP_UP_SECONDS" E2E_PREVIEW_SITE="$WEB" node scripts/admin-e2e.mjs "$PLAYWRIGHT" "$WORK" 2> >(tee "$WORK/browser-assistant.log" >&2) || fail "the assistant run failed"
fi

# Every flow this run takes, after the restarts too: a pass that was never started fails here.
node "$ROOT/scripts/admin-shots.mjs" --ran "$WORK/ran.txt" || fail "not every flow ran"
if [[ -n "$SHARD" ]]; then
  printf '\n\033[32mThe admin E2E part "%s" passed on %s:%s\033[0m\n' "$SHARD" "$STORAGE" "$SHARD_FLOWS"
else
printf '\n\033[32mThe admin E2E passed on '"$STORAGE"': a person signed in with a passkey and landed on Home, opened the approval URL an assistant got, saw the rendered diff, stepped up and approved; the changeset published; an edit after an approval showed it dropped; Settings and sign-out work; the entry editor autosaves, adds and moves components, uploads in place, shows conflicts and leases; it adds a locale, translates with Copy, restores from the history, discards, resolves a conflict marker, works in a changeset and creates an entry from a picker; it edits rich text; the preview pane shows the page beside the form, follows edits and links regions and fields both ways; the Content section tree moves pages by keyboard, drag and Move to…, makes child pages, lists types with filters, deletes and restores, works in a changeset; the preview shows an unpublished image, keeps two tabs on their own layers and works from another site; the media library uploads dropped files with their progress and refusals from the core, the focal point moves by keyboard, where used and the asset picker show, Ctrl-K searches and opens a pasted address, and a delete warns about the pages it hides; changesets are created, filled, scheduled in a time zone and published after a dry run, a changeset an agent wrote is reviewed, edited and published, Request review moves a shared draft that needs approval into a changeset, and shared-draft-only entries are added to a changeset from the library and the tree; People invites, sets roles (configuration'"'"'s read-only), shows the core'"'"'s refusals, disables and enables; a person invited in Norwegian goes the whole way in Norwegian and her changeset is approved and published; keyboard only, reflow at 320 and 640 px and reduced motion hold; four-eyes keeps an author from approving and another person approves; an author limited to one section from People sees the rest of the tree and its pages read-only; text the front end does not mark finds its field from its stega mark, the page follows the form and plain text is edited on the page; a changeset opens on its page, the site is walked and edited there; the assistant streams a request into its changeset, asks before a delete, keeps its conversation and abandons its changeset on New conversation; on the page it is pointed at a heading, shortens it, and the page shows it in its changeset; any field of the page opens over it, beside its region, in a dialog or in a drawer on a phone; an open changeset is compared on its pages, scrolled together, ticked and approved from there, and a published one at the versions it replaced and published, with its notes and placeholders; the changeset page diffs rich text inline and shows each page before and after in static pictures, and Home lists what was published recently with Compare; the switcher changes the site, each site offers its own types and previews at its own address, the Changesets list follows it and a guide is published in Docs; an article is written in write mode, a banner added from its text with / and the way back taken, and published; Statistics lists what is worth a look on counts posted through the collect endpoint, dismisses and brings back a finding, starts a page and makes a redirect from findings, and shows pages, searches, missing pages and sources; Forms lists the forms with their counts, reads a submission as text, handles it with Undo, exports CSV, moves spam back and deletes one, on a desktop and a phone; Redirects follows an address step by step and gives one that leads nowhere a redirect, published and followed; empty fields show preview placeholders, edited on the page from empty and hidden from comparison, pictures and published pages; every page is axe and CSP clean in English and Norwegian, light and dark (screenshots in artifacts/admin-shots/m16, m12-a, m12-b, m12-b2, m13-a, m13-b, m14-a, m14-b, m15-a, m15-b, m17-a, m17-b, m17-c, m22-a, m22-b, m22-c, m23, m24, multisite, writemode, statistics, forms and redirects).\033[0m\n'
fi
if [[ "${ARONIA_E2E_ADMIN_KEEP:-0}" == "1" ]]; then
  echo "The host stays at $CMS (Ctrl-C stops it). The tour again: E2E_HOST=$CMS node scripts/admin-shots.mjs $PLAYWRIGHT $WORK"
  wait "$CMS_PID"
fi
