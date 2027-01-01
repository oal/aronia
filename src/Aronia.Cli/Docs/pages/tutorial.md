# Tutorial

Build a site with Aronia in five parts: scaffold a project, model a content type, render it, let an agent draft an edit, and review and publish.

This five-part tutorial builds a working site from an empty folder. You will [scaffold a project](/docs/tutorial/create-a-project) from the template, [define a content type](/docs/tutorial/model-a-content-type) in C#, [render it](/docs/tutorial/render-it) in your front end, [have a coding agent draft a revision](/docs/tutorial/let-an-agent-draft), and [review and publish](/docs/tutorial/review-and-publish) that change yourself.

The tutorial covers all three [front ends](/docs/topics/front-ends) in the template: TanStack Start (the default) and Astro, both headless, and Razor (rendered by the host). Where steps differ, use the tabs to pick your front end. Your choice carries across every page.

Each part builds on the previous one, so work through them in order. Plan on about an hour once the template, tools, and packages are cached.

## What you need

> **TanStack Start and Astro**
>
> You need the .NET 10 SDK, Podman or Docker for Postgres, and Node.js with npm for the front end. Once you create the project and start the dev loop with `dotnet aronia dev`, run `dotnet aronia doctor` in a second terminal to verify the setup.

> **Razor**
>
> You need the .NET 10 SDK and Podman or Docker for Postgres. Razor pages render inside the host, so you don't need Node.js. Once you create the project and start the dev loop with `dotnet aronia dev`, run `dotnet aronia doctor` in a second terminal to verify the setup.

## In this section

- [Create a project](/docs/tutorial/create-a-project): Create a project with the Aronia CLI, start the dev loop, and tour the generated solution.
- [Model a content type](/docs/tutorial/model-a-content-type): Define a blog post as a C# record and watch the schema update automatically.
- [Render it](/docs/tutorial/render-it): Build a typed template for the new content type in TanStack Start, Astro, or Razor.
- [Let an agent draft](/docs/tutorial/let-an-agent-draft): Ask a coding agent to revise a post and see the edit land in an isolated changeset.
- [Review and publish](/docs/tutorial/review-and-publish): Inspect the agent's diff, preview it on the site, and publish the changeset.

Source: https://getaronia.com/docs/tutorial
