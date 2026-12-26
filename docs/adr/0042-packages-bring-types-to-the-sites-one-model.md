# Packages bring types to the site's one model

A NuGet package can bring entry types and component types, such as a forms package's form and its inputs. **The site's model names the package, and the
source generator reads the package's types from its compiled assembly together with the site's own.** The result is one model with one committed manifest, so
schema plans, GraphQL and the generated TypeScript types treat a package's type as any other.

## Considered options

- **Merge models when the host starts.** The committed manifest and the build's checks would no longer describe the whole model, and a package's component list
  couldn't hold the site's own component types.
- **Ship C# source that compiles into the site's model.** Nothing is lost to compilation, but the package's own code can't refer to its types.
- **Copy the types into the site from a template.** Works today, but a package update never improves them.

## Consequences

- Installing a package changes nothing until the model names it.
- A compiled assembly doesn't hold what the generator reads from source: initializers, starting content and route patterns. A package's types do without them, or
  say the same with an attribute, and the package's own build refuses the rest. The first cut has no page types.
- A site chooses which of its sites allow a package's type and which component types to leave out. It can't change a package's type. It replaces a component type
  with one of its own.
- A package declares a prefix that its type keys start with, since keys are stored with content and a site can't rename them. The declaration is also what marks the
  assembly as a package of content types.
- Updating a package can change the model, which is an ordinary schema plan: what removes stored content is refused until it is allowed.
