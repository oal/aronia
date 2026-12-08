# Aronia is a library hosted in your own ASP.NET Core app

Aronia ships as NuGet packages (`builder.AddAronia()`, `app.MapAronia()`) inside a host the project owns, with a
`dotnet new` template to start from. .NET teams expect to write C# next to their CMS: content types, validators,
hooks, operations and endpoints. A prebuilt server would push all of that into webhooks and plugins. The project owns its entry
point and the platform ships as versioned packages, so upgrades never rewrite project code.

## Consequences

- The public .NET API surface (abstractions, extension points) is a compatibility contract, versioned with SemVer.
- A prebuilt "no custom code" container can be offered later as a thin host built on the same packages.
