# Repository Conventions

## Commit Messages

- Prefix every commit subject line with an emoji that is loosely or directly related to the change (for example `👻`, `🛡️`, `🧪`, `⏱️`, `🧹`, `📝`). Check `git log` for examples of the existing style.
- Keep commit messages focused on the technical changes.

## Source and Test Files

- Do not add AI authorship header comments (such as `// Authored by ...`) to source or test files.

## Pull Requests and Verification

- Before opening or updating a PR, run `dotnet build` (0 warnings, 0 errors) and `dotnet test` across the solution.
- Target the active feature branch requested by the maintainer when contributing to an ongoing PR (rather than `master`), unless instructed otherwise.
