# MPL-2.0 for Aronia, MIT-0 for what the template writes

Aronia is licensed under the **Mozilla Public License 2.0**: the libraries, the CLI, the npm packages, the review UI,
the samples and the docs. The project template's content (`templates/Aronia.Templates`, everything `dotnet new aronia`
writes) is under **MIT No Attribution**, because once written it is the user's own code. A licence is hard to change
once others have contributed or depend on it, so this records why.

**The goal: no closed forks of Aronia itself, nothing asked of the sites built on it.** Aronia is a library hosted in
your own ASP.NET Core app ([ADR 0002](0002-library-hosted-in-your-app.md)) and npm packages imported by your front
end. MPL-2.0's copyleft is per file: a changed Aronia file must stay MPL-2.0 and its source must be offered to those
who receive it, while the host project, the content model, the front end and any new files around Aronia can be under
any licence, closed ones included. A fork that changes Aronia must share those changes; a site that uses it shares
nothing. It also carries an explicit patent grant, and it is compatible with the (L)GPL family.

**The template is the exception.** Its files are copied into the user's project and edited from then on, and a starter
that came with MPL obligations (or an attribution notice under MIT or Apache-2.0) would follow every project made from
it. MIT-0 asks nothing. Its LICENSE sits beside the template project, not in `content/`, so a generated project carries
no licence of ours; the NuGet package says `MIT-0`.

**Hosting.** Aronia will never sell licences, but its maintainers may offer hosting. MPL-2.0 has no network clause: a
hosting service, ours or anyone's, may run a modified Aronia without publishing the changes (only distributing it
triggers the obligation). That is accepted: a network clause would reach the sites themselves (below).

## Considered options

- **MIT or Apache-2.0:** the widest adoption and the least review for agencies, but a closed fork could take the code
  and ship changes without sharing them, which the maintainers want to discourage.
- **MPL-2.0 (chosen):** file-level copyleft; using Aronia in a closed site stays free of obligations.
- **LGPL-3.0:** copyleft at the library boundary, but its relinking terms are awkward for NuGet packages, trimmed and
  single-file .NET apps and bundled JavaScript; MPL-2.0 is simpler to follow for the same goal.
- **AGPL-3.0:** closes the hosting gap, but a site's host app links Aronia in-process, so the whole site would have to
  be AGPL; agencies and their clients wouldn't adopt it.
- **A source-available licence (BSL, Elastic, SSPL):** restricts competing hosting, but isn't open source, and the
  maintainers don't intend to sell licences that would justify it.

## Consequences

- `LICENSE` at the root is the MPL-2.0 text; `templates/Aronia.Templates/LICENSE` is MIT-0. NuGet packages say
  `MPL-2.0` (`Directory.Build.props`), except the template (`MIT-0`). The npm packages say `MPL-2.0`, and
  `scripts/pack-npm.mjs` and `scripts/pack-cli-npm.mjs` put the LICENSE file in each tarball. The CLI's release
  archives carry LICENSE beside the binary, and the Homebrew formula and winget manifest name `MPL-2.0`.
- Files carry no per-file notice: MPL-2.0's Exhibit A allows the notice in a LICENSE file in a relevant directory.
- Contributions come in under the same licence (inbound = outbound, MPL-2.0 section 2.1), so no CLA is needed; a
  Developer Certificate of Origin sign-off is enough ([CONTRIBUTING.md](../../CONTRIBUTING.md)). Relicensing later would need every contributor's consent.
- Code copied out of the samples or the docs into a closed project is MPL-2.0 code: what is meant to be copied belongs
  in the template.
