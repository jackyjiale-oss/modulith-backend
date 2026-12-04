# Contributing

How changes get from your machine to `main`: branches, commit messages and pull requests. Code naming rules are in [`docs/coding-conventions.md`](docs/coding-conventions.md).

## One-time setup

```bash
git config core.hooksPath .githooks
```

This turns on the `commit-msg` hook, which rejects commit messages that break the rules below before they're created. CI runs the same check (`build/scripts/check-commit-msg.sh`) on every pull-request title: the `commit-lint` job in `.github/workflows/pr-title.yml`, which re-runs when the title is edited, without re-running the main CI pipeline.

On Windows, keep the repository in a short folder (for example `C:\src\{project}`) or enable long paths once: the build writes files whose paths pass 259 characters from a root of about 90 characters, and a failing check stops it with error `TN0001` before that happens. The remedies (enable long paths, a shorter folder, `-p:SkipPathLengthCheck=true`) are in the "Windows: long paths" section of [`README.md`](README.md).

---

## 1. Branches

- **Trunk-based.** `main` is always releasable and protected: PR required, CI green, no force push, squash merge only. One approving review is required once the repository has two or more maintainers (GitHub does not let authors approve their own PRs).
- Branch names are `{type}/{short-kebab-description}`, optionally starting the description with an issue number:

| Type | Use for | Example |
|---|---|---|
| `feature/` | new behavior | `feature/leave-cancellation` |
| `fix/` | bug fixes | `fix/123-refresh-token-reuse` |
| `refactor/` | behavior-preserving changes | `refactor/split-outbox-dispatcher` |
| `docs/` | documentation only | `docs/runbook-key-rotation` |
| `test/` | tests only | `test/idempotency-race` |
| `ci/` | pipelines and build scripts | `ci/template-matrix` |
| `chore/` | dependencies, tooling, housekeeping | `chore/bump-ef-core` |

- Keep branches short-lived (aim for under 3 days) and rebase on `main` rather than merging `main` in.

---

## 2. Commit messages: Conventional Commits 1.0.0

### 2.1 Format

```
<type>(<scope>)!: <subject>
<blank line>
<body>
<blank line>
<footer(s)>
```

- `(<scope>)` is optional; `!` marks a breaking change.
- **Header (first line) ≤ 72 characters.**
- **Subject:** imperative mood ("add", not "added" or "adds"), starts with a lower-case letter, no trailing period. It completes the sentence *"If applied, this commit will …"*.
- **Body (optional):** explains *what* and *why*, not *how*; wrap at 72 characters.
- **Footers (optional):** `BREAKING CHANGE: <description>`, `Refs: #123`, `Closes #123`, `Co-Authored-By: Name <email>`.
- One logical change per commit. Every commit that reaches `main` builds and passes tests (squash merge guarantees this).

### 2.2 Types

| Type | Meaning | Version bump |
|---|---|---|
| `feat` | a new capability for users of the API or template | minor |
| `fix` | a bug fix | patch |
| `perf` | a performance improvement without behavior change | patch |
| `refactor` | code change that neither fixes a bug nor adds a feature | — |
| `test` | adding or correcting tests only | — |
| `docs` | documentation only | — |
| `build` | build system, MSBuild props, packages | — |
| `ci` | GitHub Actions and CI scripts | — |
| `chore` | maintenance that fits nothing above | — |
| `style` | formatting only (no code meaning change) | — |
| `revert` | reverts a previous commit | depends |

`!` after the type/scope, or a `BREAKING CHANGE:` footer, means a **major** version bump.

### 2.3 Scopes

A scope is the area the change lives in. Use one from this list, or leave it out for repo-wide changes. To add a module scope, add it to `ALLOWED_SCOPES` in `build/scripts/check-commit-msg.sh` in the same PR that adds the module (`dotnet new modulith-module` does this for you: see the README recipe "Adding a module").

| Group | Scopes |
|---|---|
| Building blocks | `shared-kernel`, `application`, `infrastructure`, `web`, `platform`, `host` |
| Cross-cutting | `persistence`, `outbox`, `idempotency`, `observability`, `security`, `i18n`, `architecture` |
| Modules | `auth`, `audit`<!-- modulith:module-scopes --> |
| Repository | `ci`, `deps`, `template`, `docker`, `adr`, `release` |
<!--#if (includeSample)-->
| Sample module | `sample` |
<!--#endif-->
<!--#if (notifications)-->
| Notifications module | `notifications` |
<!--#endif-->
<!--#if (files)-->
| Files module | `files` |
<!--#endif-->

### 2.4 Examples

| ✅ Good | ❌ Bad | Why it's bad |
|---|---|---|
| `feat(audit): add an export of the audit trail` | `Added export feature` | no type; past tense; capitalized |
| `fix(outbox): release lease when a handler throws` | `fix: bug fix` | says nothing |
| `refactor(persistence): extract UTC converter` | `refactor(persistence): Extract UTC converter.` | capitalized subject; trailing period |
| `feat(auth)!: require MFA for admin roles` | `feat(auth): require MFA for admin roles (BREAKING)` | breaking change not marked with `!` / footer |
| `chore(deps): bump Serilog to 4.3.0` | `update packages` | no type; unclear |
| `test(idempotency): cover concurrent duplicate keys` | `wip` | not descriptive; WIP never reaches `main` |

Breaking change with body and footer:

```
feat(auth)!: return 403 instead of 401 for inactive accounts

Clients could not tell "wrong password" from "account disabled",
which caused support tickets. Inactive accounts now get 403 with
code auth.account_inactive.

BREAKING CHANGE: clients must handle 403 on POST /api/v1/auth/login.
Refs: #142
```

Revert:

```
revert: feat(audit): add an export of the audit trail

This reverts commit 3f2c1ab.
```

### 2.5 Validation rule

The hook and CI apply this check (source of truth: `build/scripts/check-commit-msg.sh`):

```
^(feat|fix|perf|refactor|test|docs|build|ci|chore|style|revert)(\((<allowed-scope>)\))?!?: [^A-Z\s].*[^.\s]$
```

They also check that the header is at most 72 characters. Locally the hook lets through `Merge …`, `fixup! …` and `squash! …` messages; they disappear when the PR is squash-merged.

---

## 3. Pull requests

- **PR title = the squash-merge commit header**, so it must follow Section 2. CI checks it.
- One concern per PR. Big features land as a stack of small PRs.
- Fill in `.github/pull_request_template.md`: tests added, migration reviewed (a dropped or renamed column or table carries `[ContractMigration]`), ADR updated, no secrets, breaking API change noted, conventions followed. What counts as breaking, and how the checks work, is in [`docs/api-compatibility.md`](docs/api-compatibility.md): CI fails a pull request that breaks the OpenAPI document unless its title carries `!`; editing the title does not re-run CI, so a `!` added to it takes effect on the next push.
- Merge requires CI green (plus one approval once there are two or more maintainers). Merge with **squash**: the PR title becomes the commit header. The branch is deleted automatically.

## 4. Documentation is part of the change

Update the matching document **in the same PR** when you change any of these:

| You changed… | Update |
|---|---|
| an endpoint, error code, event, table, configuration key or background job of a module | `docs/modules/{module}.md` |
| a building block (a project under `src/BuildingBlocks/`) | `docs/building-blocks/{name}.md` |
| host pipeline, configuration sections, health checks, hosting | `docs/services/api.md` |
| module boundaries or cross-module flows | `docs/architecture/overview.md` |
| a significant or hard-to-reverse decision | a new `docs/adr/NNNN-*.md` |
| an API version, or the compatibility rules for a contract or schema change | `docs/api-compatibility.md` (including its version register) |
| how agents should work in this repo | `CLAUDE.md` |

A new module gets `docs/modules/{module}.md` copied from `docs/modules/_template.md`. Tests fail when a module or building block has no document, a module document misses a required section, or an error code or endpoint isn't documented.

## 5. Changelog, versioning and releases

- **Don't edit `CHANGELOG.md` by hand.** release-please generates it from the Conventional Commits on `main`, which is why commit and PR titles matter. You may polish wording inside the release PR.
- On every push to `main`, release-please updates a PR titled `chore(release): release <version>`. Merging it tags `v<version>`, updates `CHANGELOG.md`, and bumps the version in `Version.props` (imported by `Directory.Build.props`) and `.release-please-manifest.json` (configuration: `release-please-config.json`; workflow: `.github/workflows/release.yml`). Add a repository secret `RELEASE_PLEASE_TOKEN` (a fine-grained token for this repository only, with Contents and Pull requests read/write). Without it, release PRs are opened by `GITHUB_TOKEN` and CI does not run on them.
- SemVer: `feat` → minor, `fix`/`perf` → patch, `!` or `BREAKING CHANGE:` → major (Section 2.2). Database schema history is the EF migrations listed in each module document.
- Release checklist: the `ms` and `zh-Hans` text was reviewed by native speakers on 2026-11-30. A string added later is a draft until a native speaker has reviewed it: mark a resx entry `Draft – needs native review`, and before a release have every entry still marked reviewed and remove the comment from each that passes.

## 6. Licences

- The Modulith template repository is MIT-licensed (its `LICENSE`). A project generated from the template does not receive that licence or file; its owner chooses a licence and adds a `LICENSE` of its own.
- New NuGet dependencies, transitive ones included, must have a licence in `build/licenses/allowed-licenses.json` (MIT, Apache-2.0, BSD-2-Clause, BSD-3-Clause). The `licenses` CI job fails otherwise. To allow another licence or ignore a package, add an ADR and update `allowed-licenses.json` or `ignored-packages.json` in the same PR. Packages that declare only a licence URL or no licence at all are mapped in `build/licenses/` after the licence text has been checked; `build/licenses/README.md` records the evidence for each entry.
- Also read a new package's terms for usage or maintenance fees: a package can keep an open-source licence expression and still charge commercial users (ADR 0011). Such a package is not added.
- `THIRD-PARTY-NOTICES.md` is generated by the release workflow and attached to each GitHub Release; it is not committed.

## 7. Vulnerable dependencies

- NuGet Audit runs at every restore (`NuGetAuditMode=all`), and `NU1903` and `NU1904` (high and critical) are errors. A new advisory on a transitive package therefore breaks the build on every branch. Never suppress an advisory, turn audit off or lower its level.
- Fix it by pinning the first patched version in `Directory.Packages.props`, under `Security pins`. Transitive pinning is on, so no project needs a direct reference. Comment each pin with the advisory ids and the packages that bring it in, regenerate the lock files (`dotnet restore --force-evaluate`) and commit them. Remove the pin once the package that brings it in depends on a patched version. Check with `dotnet list package --vulnerable --include-transitive`.
