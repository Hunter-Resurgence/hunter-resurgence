# AGENTS.md

This is a public repo. The rules in [CONTRIBUTING.md](CONTRIBUTING.md#rules) apply to every file and commit message: the game is named only in README.md and in `server/Server/ProtocolLiterals.cs` (the names the client requires), and no real hosts, ids, handles or tokens appear anywhere.

## Where things are

- The project's words are defined in `GLOSSARY.md`. Use them in code, docs, issues and commits.
- How to build, test and release, and what CI does: `CONTRIBUTING.md`.
- One doc per component:
  - `docs/backup.md`: `tools/backup`
  - `docs/launcher.md`: `src/Launcher`, and the service contracts and mocks of `src/Services` ("The service layer")
    - `docs/hr-core.md`: `native/` (`hr_core.dll`, the game's fixes and the payload host) and its launcher side, `src/Launcher/HrCore.cs`
  - `docs/website.md`: `src/Web` and `src/Ui`
  - `docs/restore.md`: `src/Restore`
  - `docs/server.md` (index) and `docs/server/*.md`: `server/Server` and `server/facts`
    - `docs/mission-cases.md`: the mission objectives' cases (the runner in `server/Server.Tests`, an invented sample in `server/Server.Tests/mission-cases`), how to write and run them
  - `docs/deploy.md`: `deploy/`, `server/natpt` and the workflows
  - `docs/images.md`: the picture slots of `src/Ui` (`AssetSlot`) and the picture tools in `tools/images`
  - `docs/guide.md`: the player guide, across the tools and the website
- A change in behaviour updates its doc in the same pull request.

## Working

- Every task gets its own git worktree and branch from `origin/main`: `git fetch --prune`, then `git worktree add ../<name> -b <type>/<name> origin/main`. The main checkout stays on `main`; other work may be in progress there.
- Every edit and command targets the worktree by absolute path, so nothing lands in the main checkout by accident.
- Push from the task's worktree (`git push -u origin <branch>`). The pre-push hook runs there too and scans that worktree; it prints `clean` on success. Never use `--no-verify`.
- After the merge, remove the worktree (`git worktree remove ../<name>`) and the local branch.
- To control a browser (open a page, click, read it, take a screenshot), agents use the omp browser relay (`browser.open({ name, app: "relay", ... })` in eval), not a headless browser, Playwright or a separate browser.

## Tasks

- A task is a GitHub issue; its number `<n>` is the task id. Its body says what happens now and what is wanted, in the player's terms, and holds: Acceptance criteria (each with how it is proven: a test, a local server run, a real game run or a screenshot), Decisions (the ones taken; an open one comes with a default), what must not change, and pointers (the doc section, related issues). Issues and PRs are public: the rules above apply to their text too.
- The worktree's `<name>` (Working, above) is `<n>-<slug>`. Take the default of an open decision and list it in the PR body; do not stop to ask. If the wanted behaviour or an Acceptance criterion turns out wrong (for example, something it asks for already exists), correct it in the issue and note the change under Decisions.
- The result comes back on the PR: what changed, the proof for each Acceptance criterion, the decisions taken.
- A task is finished when the build and tests pass, every Acceptance criterion is met and ticked in the issue, a PR with `Closes #<n>` in its body and a Conventional Commits title (CONTRIBUTING.md, "Commits": it becomes the squash commit's subject) is open, and the `pr-reviewer` subagent says "ready to merge" (fix and run it again, at most 2 rounds). Then stop and wait: merge with `gh pr merge <n> --squash --delete-branch` ([ADR 0002](docs/adr/0002-squash-merge-pull-requests.md)) only when the maintainer says so.
- PR conversation and review summaries: `gh pr view <n> --comments`. Inline review comments: `gh api repos/{owner}/{repo}/pulls/<n>/comments`.
- Optimizing or research work proves its result with a benchmark: the same measurement before and after (same machine and input, several runs, the median), with the method and the numbers in the issue (a comment), the PR body and, where it helps, the commit body. An issue asking for a speed-up states its measured baseline and a numeric target in its Acceptance criteria. No "faster" or "smaller" without numbers.

## Gotchas

- Changing UI text means changing every translation. The backup tool has six in `tools/backup/Strings*.resx`; the launcher and website have 19 in `src/Ui/Strings*.resx`. `node tools/checks/translations.mjs` (CI's `checks` job) checks that every file has the same keys and `{0}` placeholders; `LauncherApp/TranslationsTests` (for `src/Ui`) also fails when a key keeps its English text in all 18 translations, so a new key must be translated, not copied.
- The launcher starts the game directly only ([docs/launcher.md](docs/launcher.md#direct-connection)); what the player kit of older launchers left is removed by `LegacyCleanup`, whose texts are the `Legacy.*` keys in the 19 `src/Ui/Strings*.resx`, checked by `LauncherApp/TranslationsTests`. The launcher's `settings.example.json` lists `server_url` and `game_web_host`, the server's key of the same name (`server/Server/settings.example.json`): change them together. The server's `crash_host` is its own (older launchers' kit sent crash reports there); the launcher has none.
- The backup tool's "What isn't saved?" dialog (resx keys `NotCovered_<n>`) mirrors the "What is not saved" section of `docs/backup.md`. Change both together.
- The website's backup tool dialog (`src/Ui` resx keys `Backup.Step<n>` and `Backup.SmartScreen`; the dialog itself is offered only until the official servers closed) mirrors the backup tool's steps and quotes its `Public_Radio` and `Start` labels; `Backup.SmartScreen` is also the Download page's and the Help page's note for the launcher's Setup and matches README's "Windows protected your PC" step. `Restore.Rule1` quotes the backup tool's `Own_Radio` label ("My account", in English where the backup tool has no translation). Change them together.
- The footer's credit "Hunter Resurgence © yinyin99" (`src/Ui/Shell/Footer.razor`) is the attribution README's AGPL-3.0 section 7(b) term requires. Never remove or reword it; a change to it changes README too.
- A change to the mission reader (`server/Server/MissionConditions.cs`) puts the counts of changed rules, the warnings that appeared or went and the rows on the invented catalogue in its PR body, never the real before/after diff of `coverage --rules`: [docs/agents/mission-reader.md](docs/agents/mission-reader.md).

## Agent skills

### Issue tracker

GitHub Issues of this repo, through the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Triage labels

The five default labels: `needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`, plus `idea`: a player's wish the maintainer has not decided on, which no agent starts. See `docs/agents/triage-labels.md`.

### Domain docs

Single context: `GLOSSARY.md` at the root and ADRs in `docs/adr/`. See `docs/agents/domain.md`.
