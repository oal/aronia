# Forms are content, submissions are not

Editors build forms, such as a contact form, without a deploy, while content types stay C# types. So **a form is an entry, and what it asks is components**
whose types are declared in the model like any other. What a visitor sends is a **submission**, which the optional forms package keeps in its own tables for a
limited time. Submissions are a buffer: they are read, passed on and deleted, and the lasting copy belongs in the system that handles them.

## Considered options

- **Forms with a builder and storage of their own.** They would need their own drafts, translation, approval, history and way between environments, or go without.
- **Forms as C# types.** Typed answers, but every new form is a deploy. Business logic that needs typed input uses an ordinary endpoint.
- **Submissions as entries.** They would get lists, search and permissions for nothing. But an entry's versions are immutable, it is copied by environment sync
  and indexed for search, and all of that works against deleting what a visitor sent.

## Consequences

- Correcting a label is a publish, with an approval where the site asks for one.
- A submission is deleted after a fixed time whether or not it was delivered or handled, so a broken integration can lose submissions. The admin shows failed
  deliveries. The alternative keeps personal data for as long as something is broken.
- Who a form's submissions are emailed to isn't content either. It decides who sees what visitors sent, so it is kept beside the submissions and takes the same permission
  to change. It has no draft, approval or sync, and is set in each environment. A field on the form would let any administrator change them, since `*` stands for every
  field permission, and would reach the Query API, history, sync and webhooks.
- Answers never go in the event log, environment sync or an agent's results. Reading them takes a permission that `*` doesn't stand for.
