# Forms: decisions so far

Working notes of a design session, not a spec. Decided 2026-12-26. Words are in [the glossary](../../GLOSSARY.md#forms); the reasons for the larger choices are in ADRs
[0041](../adr/0041-forms-are-content-submissions-are-not.md) to [0044](../adr/0044-publish-until-belongs-to-the-entry.md). The issues are labelled `forms`.

Order of work: content types from packages, matched lists and some smaller changes in the core, then forms. Publishing from and until a time is work of its own that
forms don't wait for. Changes in the core go to `main` one by one. The forms package and its front ends collect on the branch `feature/forms`. Issue
[823](https://github.com/oal/aronia/issues/823) has the order, and each issue the detailed rules.

## Content types from packages

- The model names each package, for example `[ContentModel(Include = typeof(IFormInput))]`. Installing one changes nothing by itself.
- Entry types and component types at first: no page types, no starting content, no computed values with a visibility. A default other than empty or zero is an
  attribute, and the package's own build refuses what a compiled assembly can't express. A default must never be recorded wrongly without an error.
- A site chooses which of its sites allow a package's type, and which component types to leave out. It can't change a type.
- A package marks its assembly with its prefix, such as `[assembly: ContentPackage("form")]`. That turns on the checks in its own build. An error in a package's type is
  reported in the site's build.
- A package ships its labels with its build files, and the site's own label wins. It declares no visibility groups at first.
- Updates go through the ordinary schema plan. Aronia's own packages mark a field `[Retired]` for at least one release before they remove it.
- A package declares a prefix that its type keys start with (`form`, `formEmailInput`), checked when it is built.

## Matched lists

- An opt-in on a component list field of any type, not only a form's. Each language keeps its whole list, stored as today.
- Adding, moving or removing an item changes the drafts of every language **the entry has**, in the layer written. A form that is only Norwegian never asks for
  another language.
- A field marked `[Invariant]` on an item is the same in every language and carries over like a move. Every other field is per language.
- A new item's texts are empty in the other languages, with the original shown beside them. That language can't publish until its required texts are written, and
  what it has live stays as it is.
- In a changeset, the other published languages come into it. One that exists only in the shared drafts is brought in line when the changeset is published.
- A changeset publishes everything in it, so an incomplete language stops it. The refusal offers to take that language out of the changeset.
- When only some languages are published, the change of items is carried to the shared drafts of the others.
- A removal wins over another language's edit of the item's texts. The core first saves a checkpoint of that language, so the texts can be brought back.
- The admin asks nothing when an item is added or moved. It asks before a removal only when another language has texts of its own in the item. The language switcher
  marks a language with missing texts.
- The publish dialog ticks only the open language. Others that are ready can be ticked too, and those that aren't say why. The core's rule stays the same.
- Someone who may change only some of the languages edits texts but can't add, move or remove items.
- The core does it, so agents, the CLI and the API get the same, and the result says which other languages changed.

## Publishing from and until a time

- **Publish from** is a scheduled changeset, as today. Later edits stay out of it until someone chooses to update what is scheduled, and the editor shows that there
  are newer changes.
- **Publish until** belongs to the published entry, for the whole entry or for chosen languages. It is set with a publish and approved with it, stays through later
  publishes, and works whoever set it. Forms have no closing time of their own.
- Changing or cancelling the time is a change to what is published, with an approval where publishing needs one.
- A time is refused when it is set if something live would stop the unpublish then: a required reference to the entry, or pages below it. A page's reference to a form is
  optional, so a page never stops the form's time.
- A page isn't taken down with the pages below it. Each needs a time of its own.
- If the unpublish is refused at its time all the same, the entry stays live, the editor and Today say so, and it is tried again.
- The time is carried by environment sync with what is published.

## The form

- For forms editors build. Typed input for business logic stays an ordinary endpoint.
- In this version a form belongs to one site: its page after sending, its submissions and its recipients belong to that site too. A shared form is refused at publish and cannot take submissions.
- Always an entry of its own that pages refer to. An unpublished form shows nothing where the page has it. What to say about that is the page's text.
- A form created from a page gets all the page's languages. One created on its own gets those the editor chooses.
- A page can't be published in a language its form doesn't have. The refusal offers to add the language to the form. A fallback language doesn't count. A form that has
  the language but isn't live, such as one whose time is out, doesn't stop the page. This is a mark on a reference field in the core. The reference itself is optional,
  since a required one asks that its target is live.
- Inputs: short text, long text, email, phone, number, date, one choice, several choices, a checkbox, and rich text between inputs. For a checkbox the submission
  keeps the text the visitor agreed to.
- An input may have a name for integrations, unique in the form and used as the CSV header.
- After sending: a message in the form's place, or a page on the same site to go to.
- Left out at first: uploads, conditional inputs, several pages, payments, replies to the visitor, a limit on the number of submissions.

## Drawing and sending

- The CMS sends no HTML. JavaScript front ends read the form as typed JSON and draw it with components from an npm package, for React and for Astro. Razor sites get
  Razor components from a package of their own.
- The components are unstyled and accessible, work without JavaScript, and send without loading the page again where they can. A site can replace the markup of one
  input or of the whole form.
- A site's own input is a record that implements `IFormInput`, a check in C# and a view.
- Messages to visitors come in English and Norwegian. A site adds other languages, and the host warns at startup about a language that has none.
- Razor, TanStack Start and Astro. A fully static site isn't supported.
- Checked against the form as published now. The visitor gets the form back with the answers kept. Answers to removed inputs are dropped. The labels as they were
  are stored with the submission.
- The browser posts to the site, under `/__aronia/`, and the site waits for the CMS's answer. Sending is an endpoint and not an operation, since an operation's result is
  kept for retries and answers don't belong there.
- Every submission has an id, so one that is sent again is stored once. Without JavaScript, someone who posts twice sends twice.
- When the CMS doesn't answer, sending fails openly and the answers stay on the page. The site stores nothing.
- Against spam: a same-origin check, a honeypot, rate limits and an interface for other checks. Suspected spam goes to a folder for 7 days and sends no email or
  event. When someone says that it isn't spam, both are sent then, also days later. The site sends the visitor's address for the rate limits, and it is never stored.
- In preview everything is checked, and nothing is stored or sent.

## Submissions

- Deleted after a fixed time whatever happened to them: 30 days unless the host says otherwise. The host sets a maximum and a form may choose less.
- The admin has a Forms section when the package is installed: the forms with their number of unhandled submissions. A form is edited in the ordinary editor.
- The inbox: a list per form, one submission, handled or not, spam, delete, CSV export.
- Reading takes a permission `*` doesn't stand for, and follows the limits of the grant. Agents see counts only, and the core refuses them the rest on every surface.
- Reads leave out what is past its time, also before the job has removed it.
- Unpublishing a form stops new submissions. Deleting it leaves the submissions readable until their time is out, and the warning says how many there are.
- Email to recipients holds the answers unless the host allows a link only. The reply-to is the answer to the form's first email input.
- **Recipients aren't part of the form's content.** The package keeps them by form, beside the submissions, and they are changed in the Forms section. A field would let any
  administrator change them, since `*` stands for every field permission, and would reach the Query API, history, sync and webhooks. Only someone who may read submissions
  changes them, at once and without a draft or an approval.
- In a CSV export, a cell that a spreadsheet would read as a formula is made plain text.
- `form.submitted` holds ids. Code and webhook receivers read the answers with a permission of their own.

## The package

- `Aronia.Forms`, added with `cms.AddForms()`, on Postgres and SQLite: the content types, submissions, the inbox and email. It doesn't reference `Aronia.Razor`, so a
  site with another front end installs nothing of Razor's, and a host published as native AOT can use it.
- `Aronia.Forms.Razor`, added with `cms.AddRazorForms()`, for Razor sites only: the component views and the address a form is sent to.
- `@aronia-cms/forms` on npm has the components for React and Astro.

The sample site gets a contact form. The starters don't, and the website's docs show how to add one.
