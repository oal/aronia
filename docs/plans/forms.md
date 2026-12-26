# Forms: decisions so far

Working notes of a design session, not a spec. Decided 2026-12-26. Words are in [the glossary](../../GLOSSARY.md#forms); the reasons for the larger choices are in ADRs
[0041](../adr/0041-forms-are-content-submissions-are-not.md) to [0044](../adr/0044-publish-until-belongs-to-the-entry.md). The issues are labelled `forms`.

Order of work: content types from packages, matched lists, then forms. Publishing from and until a time is work of its own that forms don't wait for.

## Content types from packages

- The model names each package, for example `[ContentModel(Include = typeof(IFormInput))]`. Installing one changes nothing by itself.
- Entry types and component types at first: no page types, no starting content, no computed values with a visibility. A default other than empty or zero is an
  attribute, and the package's own build refuses what a compiled assembly can't express. A default must never be recorded wrongly without an error.
- A site chooses which of its sites allow a package's type, and which component types to leave out. It can't change a type.
- Updates go through the ordinary schema plan. Aronia's own packages mark a field `[Retired]` for at least one release before they remove it.
- A package declares a prefix that its type keys start with (`form`, `formEmailInput`), checked when it is built.

## Matched lists

- An opt-in on a component list field of any type, not only a form's. Each language keeps its whole list, stored as today.
- Adding, moving or removing an item changes the drafts of every language **the entry has**, in the layer written. A form that is only Norwegian never asks for
  another language.
- A field marked `[Invariant]` on an item is the same in every language and carries over like a move. Every other field is per language.
- A new item's texts are empty in the other languages, with the original shown beside them. That language can't publish until its required texts are written, and
  what it has live stays as it is.
- The admin asks nothing when an item is added or moved. It asks before a removal only when another language has texts of its own in the item. The language switcher
  marks a language with missing texts.
- The publish dialog selects the languages that are ready and names those it leaves out. The core's rule stays the same.
- Someone who may change only some of the languages edits texts but can't add, move or remove items.
- The core does it, so agents, the CLI and the API get the same, and the result says which other languages changed.

## Publishing from and until a time

- **Publish from** is a scheduled changeset, as today. Later edits stay out of it until someone chooses to update what is scheduled, and the editor shows that there
  are newer changes.
- **Publish until** belongs to the published entry, for the whole entry or for chosen languages. It is set with a publish and approved with it, stays through later
  publishes, and works whoever set it. Forms have no closing time of their own.

## The form

- For forms editors build. Typed input for business logic stays an ordinary endpoint.
- Always an entry of its own that pages refer to. An unpublished form shows nothing where the page has it. What to say about that is the page's text.
- A form created from a page gets all the page's languages. One created on its own gets those the editor chooses.
- A page can't be published in a language its form doesn't have. The refusal offers to add the language to the form. A fallback language doesn't count. A form that has
  the language but isn't live, such as one whose time is out, doesn't stop the page.
- Inputs: short text, long text, email, phone, number, date, one choice, several choices, a checkbox, and rich text between inputs. For a checkbox the submission
  keeps the text the visitor agreed to.
- An input may have a name for integrations, unique in the form and used as the CSV header.
- After sending: a message in the form's place, or a page to go to.
- Left out at first: uploads, conditional inputs, several pages, payments, replies to the visitor, a limit on the number of submissions.

## Drawing and sending

- The CMS sends no HTML. JavaScript front ends read the form as typed JSON and draw it with components from an npm package, for React and for Astro. Razor sites get
  Razor components.
- The components are unstyled and accessible, work without JavaScript, and send without loading the page again where they can. A site can replace the markup of one
  input or of the whole form.
- A site's own input is a record that implements `IFormInput`, a check in C# and a view.
- Messages to visitors come in English and Norwegian. A site adds other languages, and the host warns at startup about a language that has none.
- Razor, TanStack Start and Astro. A fully static site isn't supported.
- Checked against the form as published now. The visitor gets the form back with the answers kept. Answers to removed inputs are dropped. The labels as they were
  are stored with the submission.
- When the CMS doesn't answer, sending fails openly and the answers stay on the page. The site stores nothing.
- Against spam: a same-origin check, a honeypot, rate limits and an interface for other checks. Suspected spam goes to a folder for 7 days and sends no email or
  event. The visitor's address is used for rate limits and never stored.
- In preview everything is checked, and nothing is stored or sent.

## Submissions

- Deleted after a fixed time whatever happened to them: 30 days unless the host says otherwise. The host sets a maximum and a form may choose less.
- The admin has a Forms section when the package is installed: the forms with their number of unhandled submissions. A form is edited in the ordinary editor.
- The inbox: a list per form, one submission, handled or not, spam, delete, CSV export.
- Reading takes a permission `*` doesn't stand for, and follows the limits of the grant. Agents see counts only.
- Unpublishing a form stops new submissions. Deleting it leaves the submissions readable until their time is out, and the warning says how many there are.
- Email to recipients holds the answers unless the host allows a link only, with the visitor's address as reply-to. Only someone who may read submissions changes
  the recipients, which the Query API never returns.
- `form.submitted` holds ids. Code and webhook receivers read the answers with a permission of their own.

## The package

`Aronia.Forms`, added with `cms.AddForms()`, on Postgres and SQLite. The sample site gets a contact form. The starters don't, and the website's docs show how to add
one.
