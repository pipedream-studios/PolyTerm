# Contributing to PolyTerm

Thanks for helping. Bug reports, ideas, documentation and code are all welcome.

## Where to start

| You have | Go to |
|---|---|
| A question, or something you can't get working | [Q&A discussions](https://github.com/pipedream-studios/PolyTerm/discussions/categories/q-a) |
| An idea, or a change that needs talking through | [Ideas discussions](https://github.com/pipedream-studios/PolyTerm/discussions/categories/ideas) |
| A bug you can describe | [Issues](https://github.com/pipedream-studios/PolyTerm/issues) |
| A security problem | A private report: see [`SECURITY.md`](SECURITY.md). Never a public issue, discussion or pull request |
| A theme or a terminal colour scheme | The [PolyTerm-Themes](https://github.com/pipedream-studios/PolyTerm-Themes/blob/main/CONTRIBUTING.md) repository |

## Discuss first, then open an issue

**Issues are for work that's ready to start:** a bug, or a change whose approach has been agreed. If
something still needs to be decided, please start a
[discussion](https://github.com/pipedream-studios/PolyTerm/discussions) instead of an issue or a pull request.

Start a discussion when:

- you're suggesting a new feature, or a change to how an existing one behaves
- there's more than one reasonable way to do it
- it affects the architecture, stored data or security, or adds a dependency
- you're not sure whether it's a bug, or whether it fits PolyTerm

Once there's agreement, open an issue that sums up what was decided and links to the discussion.

**You don't need a discussion** for a clear bug, a typo or a small documentation fix.

## Reporting a bug

Search the [existing issues](https://github.com/pipedream-studios/PolyTerm/issues?q=is%3Aissue) first, then
include:

- your PolyTerm version, how you installed it, and your operating system
- the protocol or feature involved, and the server's software if it matters
- the steps to reproduce it, what you expected and what happened instead
- a [log](README.md#troubleshooting-logs) or a screenshot, if it helps

Leave out passwords, keys and private host names. Logs can contain some of these, so check one before you
attach it.

## Making a change

1. **Find or open an issue.** Comment on it to say you're working on it, so that nobody does the same work
   twice. A typo or small documentation fix can go straight to a pull request.
2. **Fork the repository** and create a branch from `main`.
3. **Build it:** see [Building from source](README.md#building-from-source). Compiler warnings count as errors.
4. **Read the [design principles](docs/polyterm-spec.md#design-principles)** before changing how parts fit
   together. [`docs/architecture.md`](docs/architecture.md) explains the code's layout.
5. **Add or update tests** for what you changed, and update the documentation if people will notice the
   difference.
6. **Run the tests:**

   ```bash
   dotnet test --solution PolyTerm.Portable.slnx                    # Linux and macOS
   dotnet test --solution PolyTerm.slnx -p:SkipFlaUITests=true      # Windows
   ```

   [`docs/testing.md`](docs/testing.md) has the details and conventions.

## Opening a pull request

- **Keep it to one change.** Smaller pull requests are easier to review.
- **Say what changed and why,** and link the issue, for example `Closes #123`.
- **Say how you tested it,** and on which platforms. PolyTerm runs on Windows, macOS and Linux, so mention any
  you couldn't try.
- **Add screenshots** for changes people can see.
- **Get the checks passing.** `CI result` has to pass before a pull request can be merged.

A maintainer reviews every pull request, and may ask for changes. If it's a larger piece of work that isn't
ready, open it as a draft.

## Being respectful

Be kind and patient, and keep criticism to the work, not the person.

## Licence

PolyTerm is licensed under the GNU General Public License, version 2 or later
([full text](LICENSE)). By contributing, you agree that your contribution is under the same licence. Only submit
work that you have the right to license that way, and say where any code or assets that aren't yours came from.
