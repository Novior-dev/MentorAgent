# Security policy

## Reporting a vulnerability

Report a vulnerability privately, by e-mail to **security@mentoragent.net**. Please do not open a public issue
for it.

Say which package and version you used, what you found and, if you can, how to reproduce it.

## What happens next

- **Within 5 working days** we acknowledge the report and tell you what happens next. This is a best-effort
  commitment, not a contractual one.
- **A serious vulnerability** is fixed in a patch release of the latest minor version as soon as the fix is
  ready (below).
- **When the fix is released** we announce it as a GitHub Security Advisory on
  [Novior-dev/MentorAgent](https://github.com/Novior-dev/MentorAgent/security/advisories), and in the release
  notes of the version that fixes it: its section of `CHANGELOG.md`, which nuget.org shows, and its page in the
  documentation at [docs.mentoragent.net](https://docs.mentoragent.net).

## Supported versions

**From 1.3.1**, the security fixes that earlier versions of this page promised for 1.0.x (until 21 January 2027), 1.1.x
(until 27 January 2027) and 1.2.x (until 5 February 2027) are withdrawn: upgrade to the latest minor version, which is
compatible.

- Only the latest minor version gets fixes. They ship in its patch versions, built from its release branch and
  grouped: one patch for a set of defects, not one for each. A security fix ships as soon as it is ready.
- Every fix of a patch is also in the next minor version.
- Earlier minor versions get no more fixes, security fixes included: upgrade to the latest one, which is compatible
  in its public API, because every package is checked against the public API of the last published version before
  it is released. A change of behaviour that a feature needs is marked **Breaking** in its section of `CHANGELOG.md`,
  with what to check before upgrading.
- A new major version will state its support window when it is released.
- Release candidates and previews get no fixes.

| Version | Fixes |
|---|---|
| 1.8.x (latest minor) | ✅ Every fix |
| Earlier minor versions | ❌ Upgrade to the latest minor version, which is compatible |
| Release candidates and previews | ❌ |

## How a release is built

Every release is built by Novior's release pipeline, on hosted build agents, never on a developer's machine. The
pipeline runs in Novior's Azure DevOps and is not part of this repository. For each version it:

1. builds the library from a clean checkout and runs the whole test suite with the release checks on;
2. pushes the public snapshot of the source to [Novior-dev/MentorAgent](https://github.com/Novior-dev/MentorAgent)
   and tags it `v<version>`;
3. builds the seven packages from a clean clone of that public snapshot, so each package's `.nuspec` names that
   commit and its SourceLink points to it on GitHub;
4. checks the packages before anything is published: seven of them, each with the version being released, the
   public commit and its SBOM;
5. pushes them to nuget.org, with their symbols (`.snupkg`) to the NuGet symbol server, and attaches the same
   `.nupkg` files to the GitHub release `v<version>`.

Publishing to GitHub (steps 2 to 4) and to nuget.org (step 5) each waits for a person's approval.

To check a package you downloaded:

- **Its commit:** the `repository` element of the package's `.nuspec` has a `commit` attribute. It is the commit
  that the tag `v<version>` points to on GitHub.
- **Its signature:** the packages carry no author signature. nuget.org adds its repository signature to every
  package it serves, and `dotnet nuget verify --all <package>.nupkg` checks it.

### Reproducible builds

The same commit, built in the same folder, gives the same DLLs. Built in another folder, the two packages with
Razor components, `Novior.MentorAgent` and `Novior.MentorAgent.Abstractions`, differ only in the fields tied to
the PDB (its timestamp, the MVID and the PDB id), because the Razor compiler writes the path of the `.razor` files
into the PDB. The DLLs of Server, Blazor and Declarative are the same byte for byte; for Scanner and Cli this is
checked at each release, on the candidate built from a clean copy. Compare the DLLs, not the whole
`.nupkg`: its SBOM carries the date and a new namespace at every pack.

## Software bill of materials (SBOM)

From 1.1.0, each package carries its SBOM: an SPDX 2.2 document at `_manifest/spdx_2.2/manifest.spdx.json` inside
the `.nupkg`, with its SHA-256 next to it in `manifest.spdx.json.sha256`. Microsoft.Sbom.Targets writes it when
the package is packed; it is a build tool, not a dependency of the package. The document names Novior as the
supplier and lists:

- every file of the package, with its SHA-1 and SHA-256;
- the NuGet packages the build found.

The tool has two limits. The list of packages also has some that are used only to build: the SBOM tool itself,
and the previous version of the package, which the build compares the new one against. And it leaves out the
dependencies between the seven MentorAgent packages, which the `.nuspec` lists.

You find it:

- in the NuGet global packages folder, after a restore:
  `~/.nuget/packages/novior.mentoragent/<version>/_manifest/spdx_2.2/manifest.spdx.json`
  (`%UserProfile%\.nuget\packages\…` on Windows), and the same for the other library packages. The CLI, a .NET
  tool, is there only as a local tool (`dotnet tool restore`); installed with `-g` it is under
  `~/.dotnet/tools/.store/novior.mentoragent.cli/<version>/`;
- inside the `.nupkg` itself, which is a zip file, downloaded from nuget.org or from the GitHub release.
