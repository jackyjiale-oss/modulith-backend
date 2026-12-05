# Repository Management

How the Modulith GitHub repository is configured and run. This file is about the **template repository only** and is not copied into generated projects.

| | |
|---|---|
| Repository | <https://github.com/jackyjiale-oss/modulith-backend> |
| Clone | `git clone https://github.com/jackyjiale-oss/modulith-backend.git` |
| Visibility | Public |
| Default branch | `main` (protected) |
| Licence | MIT ([`LICENSE`](../LICENSE)) |
| Package (Plan 7c) | `Modulith.Backend.Templates` on nuget.org, published by `release.yml` after an approval ([`releasing.md`](releasing.md), [ADR 0037](adr/0037-publishing-the-template-package.md)) → `dotnet new modulith-backend` |

## 1. Commit identity

Commits in this public repository use the maintainer's GitHub **noreply** address, so no work email is published. It is set per repository, so global git config is untouched:

```bash
git config user.name "jackyjiale-oss"
git config user.email "272155658+jackyjiale-oss@users.noreply.github.com"
```

Also tick **Settings → Emails → "Block command line pushes that expose my email"** on github.com. That way a commit made with the wrong identity is rejected instead of published.

## 2. Repository settings

Applied by [`build/scripts/configure-github-repo.sh`](../build/scripts/configure-github-repo.sh) (GitHub CLI). The script is idempotent; `--dry-run` prints what it would do. The rows below are the target, not the state of this repository: as of 2026-11-13 the script has not been run here (merge commits and rebase merges are still allowed, and auto-merge and automatic head-branch deletion are off); Section 3 says which protection exists.

| Setting | Value | Why |
|---|---|---|
| Description / topics | "Modulith Backend: a production-ready ASP.NET Core 10 modular-monolith template"; `dotnet`, `aspnetcore`, `csharp`, `modular-monolith`, `clean-architecture`, `dotnet-template`, `template`, `minimal-api` | Discoverability |
| Merge methods | **Squash only**; merge commits and rebase merges off | One Conventional Commit per PR on `main`, which feeds release-please |
| Squash commit message | title = **PR title**, body = PR body | The CI-checked PR title becomes the commit header and changelog entry |
| Auto-delete head branches | on | No stale branches |
| Auto-merge, "update branch" button | on | Merge as soon as checks pass |
| Wiki, Projects | off | Docs live in `docs/`; one source of truth |
| Dependabot alerts + security updates | on | Vulnerable dependency PRs (version updates come from `.github/dependabot.yml`) |
| Secret scanning + push protection | on | Blocks pushes that contain credentials |
| Private vulnerability reporting | on | Matches [`SECURITY.md`](../SECURITY.md) |

## 3. Branch protection on `main`, in phases

Required status checks must already exist (have run at least once), or GitHub blocks every merge. Protection is therefore tightened as the plan delivers CI:

| Phase | When | Command | Adds |
|---|---|---|---|
| 0 | now (repo bootstrap) | `bash build/scripts/configure-github-repo.sh` | PR required; 0 approvals (solo maintainer: GitHub doesn't let you approve your own PR); linear history; no force pushes or deletions; conversations must be resolved |
| 1 | after plan Task 14 is merged | `… --checks build-test,template-smoke,commit-lint` | required CI checks, branch must be up to date |
| 2 | after plan Task 17 is merged | `… --checks build-test,template-smoke,commit-lint,licenses` | licence check |
| 3 | when a second maintainer joins | `… --checks … --approvals 1`, plus the "Require review from Code Owners" setting (the template repository already has a `.github/CODEOWNERS` for `.gitleaks.toml` and `.github/`, which only requests the owner's review until then; a generated project writes its own) | human review |
| 4 | after the delivery-pipeline PR (Plan 6, Section 5) is merged and each new job has run once | `… --checks build-test,template-smoke,commit-lint,licenses,container,codeql,gitleaks` | the image check, code scanning and secret scanning |
| 5 | after the template-matrix workflow is merged and each of its five checks has run once on a pull request | `… --checks "…,template-matrix (all-on),template-matrix (all-off),template-matrix (no-notifications),template-matrix (no-sample),template-matrix (memory-cache)"` | the switch combinations (quote the list: the names contain spaces) |
| 6 | after the project-index workflow is merged and its check has run once on a pull request | `… --checks "…,project-index"` | the code-map check (template repository only: generated projects have no such workflow, so this phase does not apply to them) |
| 7 | after the item template's PR is merged and each of its two checks has run once on a pull request (required; the owner's protection carried both by 2026-12-01) | `… --checks "…,module-template (all-on-contracts),module-template (all-off-multiword)"` | the module item template legs (template repository only; quote the list) |
| 8 | after the package PR is merged and each of its two checks has run green on `main` (required; the owner's protection carried both by 2026-12-01) | `… --checks "…,package-smoke (all-on),package-smoke (all-off)"` | the template package legs (template repository only; quote the list) |
| 9 | after the cross-version check's PR is merged and `module-compat` has run green on a pull request (required since 2026-12-01, added by the owner after its first green run on pull request #88) | `… --checks "…,module-compat"` | the cross-version module check (template repository only; the summary job, whose name does not change when a release adds a version) |
| 10 | after the Files module's PR (the fourth switch, `files`) is merged and `template-matrix (no-files)` has run green on a pull request; **the owner adds it** | `… --checks "…,template-matrix (no-files)"` | the sixth `template-matrix (…)` leg (template repository only; quote the list) |

State of this repository, as of 2026-11-14: the protection on `main` was applied directly with `gh api -X PUT repos/jackyjiale-oss/modulith-backend/branches/main/protection`, by the repository owner, and not with the script (a first attempt on 2026-11-13 never took effect: the endpoint kept answering 404, so `main` was unprotected until 2026-11-14). It carries only the required status checks of phase 6 (`build-test`, `template-smoke`, `commit-lint`, `licenses`, `container`, `codeql`, `gitleaks`, the five `template-matrix (…)` checks and `project-index`, 13 in all) with the branch required to be up to date, and it blocks force pushes and deletion of `main`. It has no pull request requirement, no linear-history rule, no conversation rule and does not apply to administrators (`enforce_admins` is off), so the phase 0 rules are not in place; a push to `main` is still blocked by the required checks unless an administrator makes it. As of 2026-12-01 the owner's protection requires 18 checks: those 13, the two `package-smoke (…)` and two `module-template (…)` checks (phases 7 and 8) and `module-compat` (phase 9), still with the branch required to be up to date and the other settings as described. Running the script later replaces this protection with the full set above. Reading or changing protection needs an administrator: a collaborator with push access gets a 404 from the protection endpoint, so check it with the owner account.

The check names are job names: `build-test`, `template-smoke`, `licenses` and `container` run in `.github/workflows/ci.yml`; `codeql` in `codeql.yml`; `gitleaks` in `gitleaks.yml`; `commit-lint` (the PR-title check) runs in `.github/workflows/pr-title.yml`, so that editing a PR title re-runs only it. Two more jobs of `ci.yml` run the Pester tests of the IIS script: `scripts` on Ubuntu (PowerShell 7, the mocked tests) and `scripts-windows` on a Windows runner (Windows PowerShell 5.1, the real `robocopy` included). Neither is a required check. A Windows runner costs more minutes than an Ubuntu one (twice as many on a private repository), so require `scripts-windows` only for a project whose deployment relies on the IIS script.

A full run of the template smoke (the `template-smoke` job and every matrix leg) also runs the repository's own script tests. The first of them, `build/scripts/tests/static-rules.test.sh`, reads the workflows, scripts and C# files as text and holds five rules: no `${{ ... }}` expression inside a `run:` step of any workflow (a value reaches a step through `env:`, or text an outsider chose would run as script); every `git ls-files` reads its names with `-z` or `core.quotepath=off` (git prints a non-ASCII path quoted otherwise); no switch marker between two lines of a C# doc comment (`///`), where it would split the comment into two halves that are not valid XML in the template's own tree; an `actions/setup-dotnet` step with `cache: true` carries the template-repository limit of its job's template-only steps (a generated project would otherwise fail the post-job cache save); and `.dockerignore` lists `**/appsettings.*.json`, so a developer's local settings override is not copied into the image, without excluding `appsettings.json`. It runs in about a second on its own: `bash build/scripts/tests/static-rules.test.sh`.

`.github/workflows/template-matrix.yml` (template repository only: `.template.config/template.json` leaves it out of generated projects) generates the template with each switch combination and runs `bash build/scripts/template-smoke.sh --integration` on the result, so a project that turns a switch off still builds and passes its tests. The all-on `template-smoke` job in `ci.yml` stays the fast required check; the matrix adds to it and does not replace it. Its job `template-matrix` runs six legs on every pull request, push to `main` and manual run, with the check names `template-matrix (all-on)`, `template-matrix (all-off)`, `template-matrix (no-notifications)`, `template-matrix (no-sample)`, `template-matrix (memory-cache)` and `template-matrix (no-files)` (the last added with the Files module, whose switch is not part of the pairs: `all-off` turns it off with the rest). The job `template-matrix-pairs` adds three two-switch combinations (`no-notifications-memory`, `no-notifications-no-sample`, `no-sample-memory`) on pushes to `main` and manual runs only, never on pull requests, so its checks must never be required. The five `template-matrix (…)` checks joined the required list (phase 5) when the protection was applied on 2026-11-14, after the matrix had run on pull requests; GitHub blocks every merge when a required check has never run. The sixth, `template-matrix (no-files)`, is not required yet: the owner adds it (phase 10) once the Files module's pull request is merged and the check has run green, so six `template-matrix (…)` checks are then required.

The job `module-template` in the same workflow (check names `module-template (all-on-contracts)` and `module-template (all-off-multiword)`, on every pull request, push to `main` and manual run) generates a project, adds a module with the `modulith-module` item template ([ADR 0036](adr/0036-module-item-template.md)) and runs `bash build/scripts/template-smoke.sh --integration --gates --add-module NAME` on the result: `Billing` with `--module-contracts` and all switches on, and `LeaveManagement` with every switch off. Its two checks are required (phase 7): the owner adds checks like these to the protection after the pull request that introduces them is merged and they have run once, or GitHub blocks every merge.

`.github/workflows/project-index.yml` (template repository only: `.template.config/template.json` leaves it out of generated projects, like `template-matrix.yml`) keeps the code map in `docs/superpowers/index/` (a hand-written `MAP.md` plus generated shards) current. Its single job, with the check name `project-index`, runs the generator's own test (`bash build/scripts/tests/project-index.test.sh`) and then `bash build/scripts/project-index.sh --check` on every pull request, push to `main` and manual run, and fails when the committed index differs from what the generator produces. It is a required check (phase 6), added on 2026-11-14 after it had run on pull request #36, for the reason given above.

The job `package-smoke` in the same workflow (check names `package-smoke (all-on)` and `package-smoke (all-off)`, on every pull request, push to `main` and manual run) packs the checkout into `Modulith.Backend.Templates`, installs the package and runs `bash build/scripts/template-smoke.sh --from-package --generate-only` with all switches on and with all off. It fails when a project generated from the package differs from one generated from the checkout, or when a short name is missing. It publishes nothing. Its two checks are required (phase 8), added after their first green run, or GitHub blocks every merge.

The jobs `compat-versions`, `module-compat-leg` and `module-compat` in the same workflow are the cross-version module check ([ADR 0043](adr/0043-version-1-0-and-what-the-package-promises.md), design `docs/superpowers/specs/2026-11-30-module-compat-check-design.md`), on every pull request, push to `main` and manual run. `compat-versions` runs `build/scripts/resolve-compat-versions.sh`, which reads the checkout's major from `Version.props` and nuget.org's version list and prints the oldest and the newest stable release of that major (`["1.0.0"]` today, `[]` when the major has no release yet). Each `module-compat-leg (VERSION, SHAPE)` runs `bash build/scripts/template-smoke.sh --from-release VERSION …`: it downloads that published package, generates a project from it, adds a module with the **checkout's** item template (`Billing` with a Contracts project and all switches on, or `LeaveManagement` with every switch off) and runs the module checks, a locked-mode restore, the second-run check (exit 73), a Release build and the unit and architecture tests. NuGet audit is off for these legs. The leg names hold a version, so they must never be required; the summary `module-compat` (`if: always()`, a pass when the matrix is empty, a failure when any leg failed or was cancelled or the version list could not be read) has a fixed name and is the one to require (phase 9, required since 2026-12-01). A pull request can pass today and fail after the next release, because the newest release moves: that is intended. It needs nuget.org to be reachable and does not start the host or run the integration tests. A leg can also go red without a module problem when the checkout's SDK feature band moves past the one the oldest release pins (new analyzer warnings in that release's own code, which Release builds treat as errors); the failing step in the log says which case it is (design, Section 7).

On a pull request the `build-test` job also compares the OpenAPI document with the base branch's (`OpenApiBaselineTests`, [`api-compatibility.md`](api-compatibility.md)) and fails on a breaking change unless the PR title carries `!` (`feat(api)!: …`); the title is read when the job runs, so push again after adding the `!`.

`enforce_admins` stays **off** so the owner can repair a broken `main` in an emergency. Use it only for that.

## 4. Day-to-day workflow

- Every change goes through a branch and a PR ([CONTRIBUTING.md](../CONTRIBUTING.md)). Plan execution works **one task = one branch = one PR**. Branches are named after the task, e.g. `feature/task-01-repository-foundation`. The PR title is the task's commit header, and it's squash-merged when CI is green.
- Releases: release-please keeps a `chore(release): release x.y.z` PR open. Merging it tags `vx.y.z`, writes `CHANGELOG.md` and creates the GitHub Release (plan Task 17). It runs with the repository secret `RELEASE_PLEASE_TOKEN`, a fine-grained PAT for this repo only with Contents + Pull requests read/write: PRs opened with the default `GITHUB_TOKEN` do not trigger CI, so the release PR could never get its required checks.
- The package: the same release run also packs the template and pushes it to nuget.org (job `publish-package` in `release.yml`, only where `build/pack/Modulith.Templates.csproj` exists, so generated projects skip it). It runs in the GitHub environment `nuget`, which has the owner as required reviewer, so nothing reaches nuget.org until the owner approves the job. The environment secret `NUGET_USER` holds the nuget.org profile name; there is no API key, because a trusted-publishing policy on nuget.org (owner, repository, `release.yml`, `nuget`) lets the job exchange its identity token for a one-hour key. Setup, cutting a candidate, the v1.0 checklist and recovery: [`releasing.md`](releasing.md).
- Dependabot PRs: titles are `chore(deps): bump …` (NuGet) and `ci(deps): bump …` (actions), configured in `.github/dependabot.yml`. The `commit-lint` job skips Dependabot because long package names exceed 72 characters. Let CI run, check the changelog for breaking changes, and squash-merge. Major updates of the packages that ship with the .NET major version (`Microsoft.AspNetCore.*`, `Microsoft.Extensions.*`, `Microsoft.EntityFrameworkCore*`, `System.Security.Cryptography.*`) and of the `dotnet/sdk` and `dotnet/aspnet` images are ignored in `.github/dependabot.yml`: they depend on each other and on `global.json`, so a single one fails restore. Take the next .NET as one deliberate change and remove the ignore rules in the same pull request.

## 5. The delivery pipeline (Plan 6)

Design: [`docs/superpowers/specs/2026-11-02-delivery-pipeline-design.md`](superpowers/specs/2026-11-02-delivery-pipeline-design.md); plan: [`docs/superpowers/plans/2026-11-02-delivery-pipeline.md`](superpowers/plans/2026-11-02-delivery-pipeline.md); decision: [ADR 0033](adr/0033-delivery-pipeline.md); runbooks for generated projects: [`docs/deployment/`](deployment/README.md) (the pipeline, its variables and secret, Docker, IIS, migrations, the production checklist).

What this repository does with it: `ci.yml` gains the jobs `container` (builds `build/docker/Dockerfile` and runs `build/scripts/container-verify.sh`), `scripts` (Pester and PSScriptAnalyzer for `deploy-iis.ps1`) and `actionlint`; `codeql.yml` and `gitleaks.yml` run on every pull request and weekly; `cd.yml` and `release.yml`'s `cd` job run, but `cd.yml`'s `detect` job finds `.template.config` and skips `image` and every job after it, so **this repository publishes no image and deploys nothing**. A generated project has no `.template.config` and gets the whole pipeline.

The settings the template repository needs for it:

| Setting | Value | Why |
|---|---|---|
| Variables `DEPLOY_ENABLED`, `IIS_ENABLED` | unset | Nothing is deployed from here; the deploy jobs are skipped anyway. |
| Variable `CODEQL_ENABLED` | unset | The repository is public, so CodeQL is free; the first run may ask for code scanning to be allowed under Settings, Advanced Security. |
| Environments `staging`, `production` | none | Only generated projects create them. |

Required checks (Section 3, phase 4): `container`, `codeql` and `gitleaks` join the list once each has run at least once on a pull request, or GitHub blocks every merge. `actionlint` and `scripts` also exist and may be added. When `cd.yml` calls `ci.yml`, the called jobs show as `ci / build-test` and so on in that run only; the check names on a pull request do not change.

Things to do when the plan's first pull request is open, none of which had been done when the plan was written: check that the `container`, `scripts`, `actionlint`, `codeql` and `gitleaks` jobs are green on it; read the first `container-verify.sh` run in the log; confirm CodeQL's upload works for a Dependabot pull request; add a `.github/CODEOWNERS` entry for `.gitleaks.toml` and `.github/` with the second maintainer (phase 3), because a pull request can edit the allowlist that scans it; raise the pinned tools by hand when they age (gitleaks 8.30.1 with its SHA-256, actionlint 1.7.12, Pester 5.9.1, PSScriptAnalyzer 1.25.0; Dependabot sees none of them).
