# Contributing

Thank you for looking at MentorAgent. This page says how to report a problem, how to propose a change, and how to
build and test the library on your machine.

## Issues are welcome

Report a bug or ask for a feature with the forms of *New issue*. Questions go to
[Discussions](https://github.com/Novior-dev/MentorAgent/discussions), and a vulnerability goes privately to the
address in [SECURITY.md](SECURITY.md). [SUPPORT.md](SUPPORT.md) says where each thing goes, and how soon we answer.

If you are new here, the issues with the label
[`good first issue`](https://github.com/Novior-dev/MentorAgent/labels/good%20first%20issue) are small and say all
you need to know to do them.

## Proposing a change

This repository is a copy of our internal one, published at every release, so a pull request merged here would be
lost with the next release. For now we do not merge pull requests. A change still reaches the library this way:

1. **Open an issue first**, or comment on an existing one, and say what you want to change and why. We answer
   whether it fits before you spend time on it.
2. **Make the change on your copy** and check it builds and its tests pass (below).
3. **Attach it to the issue**: a patch (`git format-patch`) or a diff, with the tests you added. A link to a branch
   of your fork is fine too.
4. **We bring it into the internal repository**, review it there, and it ships with the next release. The issue
   says which release, and [CHANGELOG.md](CHANGELOG.md) says what changed.

A change to the code comes with a test that fails without it. A change that the README describes comes with the
README's lines: the documentation tests read them.

## Building and testing it

The repository pins the .NET SDK in [`global.json`](global.json) (rollForward `disable`): install that exact
version. The packages of each release are built with the same SDK.

```bash
dotnet build Novior.MentorAgent.slnx -c Release
dotnet test Novior.MentorAgent.slnx -c Release --no-build
```

- **No model, no key, no network.** The tests drive the library with scripted chat clients: nothing calls a real
  model.
- **Build the solution first.** `dotnet test` alone builds only the projects the tests reference, and some tests
  read the packages every project builds.
- **The documentation is tested too.** The tests in `Novior.MentorAgent.Tests/Docs` read the READMEs and
  [ACTION-RULES.md](ACTION-RULES.md): an option or an action rule you add needs its line there.
- **The tests that read the samples** look for the samples' repository next to this one; without it they are
  skipped, and say why.

## What happens to an issue

When we confirm a bug or accept a request, it becomes an item of our internal backlog, with a link to the issue.
The backlog is where the work is planned and followed; the issue stays the place to talk about it with you. The
change ships in a release, and [CHANGELOG.md](CHANGELOG.md) says what each release changed.

## Code of conduct

Everyone who takes part follows our [code of conduct](.github/CODE_OF_CONDUCT.md).
