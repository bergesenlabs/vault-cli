---
name: pr-ready
description: Take a vault-cli branch from "code written" to "merged" - a focused dotnet test run, one push, the three CI jobs on the bergesen-big Linux and Windows runners, and a merge commit. Use when finishing an issue or PR in bergesenlabs/vault-cli, or when asked to validate, ready, or merge a branch here.
---

# Getting a vault-cli branch merged

What is scarce here is the self-hosted runner pool on bergesen-big, shared with every other private repository in the bergesenlabs org: each push to a pull request runs two jobs on the Linux runner and one on the Windows runner. The suite itself is small and fast (about 10 seconds), so the cost is the queue, not the tests.

Follow the phase order in mypilot's `pr-ready` skill, and `ci-cd` for the pipeline half of its review gate. This file supplies the commands and the policy; it does not restate the order.

## Phase 1 - Validate locally

`global.json` pins the SDK with no roll-forward (README, "Building"). If the pinned SDK is not installed, run `dotnet build` and `dotnet test` from a directory outside the repository (for example the scratchpad) with the project path as the argument: the SDK is chosen from the working directory's `global.json`, so a newer SDK builds it. That restore rewrites `src/Vault.Cli/packages.lock.json` for the newer SDK; restore it with `git checkout -- src/Vault.Cli/packages.lock.json` before committing. `dotnet format` reads the repository's pin regardless; to run it, change the version in `global.json` temporarily and restore the file before committing. Never commit a moved pin unless the change is the SDK move itself.

Focused run, from the repository root with the pinned SDK:

    dotnet test tests/Vault.Cli.Tests --configuration Release --filter "FullyQualifiedName~<TestClass>"

Build and format:

    dotnet build --configuration Release
    dotnet format --verify-no-changes

- There is no affected-tests selector; CI runs the one test project whole.
- The test project is the fast unit tier and takes seconds, so running it whole once before pushing is fine; it is not a "whole suite" in the costly sense.
- **Never run at all:** nothing destructive exists here. Do not regenerate the lock file except with an SDK move (README).

## Phase 2 - The review gate

### Independent review

Changes to the transport, the credential, the exit codes, or anything that reads or prints a value are tier (c): use the `fresh-review` agent. A change to the exit-code rules or the transport is also a change to ADR 0015 in bergesenlabs/vault and needs a dated note there (CLAUDE.md).

### The pipeline

Org runners `linux-1` (`[self-hosted, bergesen-big, Linux]`) and `windows-1` (`[self-hosted, bergesen-big, Windows]`, a service running as `NETWORK SERVICE`), started with bergesen-big. One push occupies them for a few minutes.

- Check names: `restore, audit, format, build, test`, `CodeQL`, and `build, test (Windows)`, from the workflow `Pull Request Validation`. Each is one job, no matrix. The first enforces the 85% line-coverage floor over the Linux run only, so Windows-only code counts as uncovered there; the second fails on any CodeQL `security-extended` finding; the third builds and runs the test project on Windows, where the `WindowsFact` tests (Credential Manager, named pipes) run.
- Wait with `gh run watch <run-id> -R bergesenlabs/vault-cli --exit-status` in the background.
- The workflow runs on `pull_request` `edited` too, and its concurrency group cancels the run in progress, so editing a pull request's title or body after the push throws that run away and queues a fresh one on the shared runners. Write the body before the first push (`gh pr create --body-file`), and put later notes in a comment, which triggers nothing.
- Known flakes: none recorded.
- `vault run`'s tests start a real child: the test assembly itself, through the dotnet host, whose entry point is `TestChild.Main` (so the test project sets `GenerateProgramFile` to false). Those run on both jobs; the ones about signals, `/proc`, execute bits, and symbolic links are `LinuxFact` or `LinuxTheory`, and the `cmd`, `powershell`, batch-file, and `NTSTATUS` ones are `WindowsFact`.
- `LinuxFact` tests (key-file modes, process signals, a redirected-stdout process run) are skipped on Windows and run only in the Linux job; `WindowsFact` tests are skipped on Linux and run locally on Windows and in the Windows job. The Credential Manager tests write and delete throwaway `vault-cli-test/<guid>` entries and never touch a real one.

### The deployed environment

None. The CLI is not deployed. Release binaries come from `.github/workflows/release.yml`, which a `v*` tag push or a dispatch on `main` naming a tag runs (README, "Releases"); a pull request never runs it, so a change to it is proved by its tests (`ReleasePipelineTests`, `ReleaseScriptTests`) and by the next release.

## Phase 3 - Merge

**Autonomous merge is authorized here, as in every repository the user owns.** No extra gate beyond green CI for the head commit and the review the tier requires.

- Merge style: merge commit (`gh pr merge <n> --merge --delete-branch`), with the PR body carrying the reasoning.
- Remove the task worktree after the merge; leave `C:\src\vault-cli` on `main`.

## Phase 4 - Where the decision goes

A decision about transport, credentials, exit codes, or distribution goes in ADR 0015 in bergesenlabs/vault as a dated note. The durable user-facing half goes in `docs/cli.md`, which tests hold to the code (the exit-code table and the reference examples). Otherwise, one comment on the story's issue at merge.

## Test cost tiers

None yet beyond the one fast test project; there are no integration or smoke categories. A story's smoke criterion against a locally started `Vault.Web` has no mechanism here and is run, or reported as not run, by hand.

## What runs when

- Per commit, locally: the focused test class, the build.
- Per pull request, in CI: the three jobs above.
- At merge: the same workflow on `main`.
- On a schedule: Dependabot for NuGet and actions (`.github/dependabot.yml`).
- On demand only: `workflow_dispatch` of `Pull Request Validation`.
- On a `v*` tag push, or a dispatch on `main` naming a tag: `Release`, on `linux-1`.
