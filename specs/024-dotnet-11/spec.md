# Feature Specification: reins on .NET 11

**Status**: Planned, not started | **Created**: 2026-12-27 | **Depends on**: the current work ([022](../022-approvals/spec.md) step 5) being finished and released on .NET 10

The owner decided on 2026-12-27: `reins` moves to .NET 11 after the current work, as a version of its own.

## Why

`reins` starts `git` many times, and on macOS .NET 10 is slow at starting a program: it copies its own process first (`fork`). .NET 11 uses `posix_spawn`. Microsoft names up to 100 times faster starts on Apple Silicon [[1]](https://devblogs.microsoft.com/dotnet/process-api-improvements-in-dotnet-11/).

Measured on one Mac with Apple Silicon on 2026-12-27, the same net10.0 build on both runtimes:

| | .NET 10 | .NET 11 |
|---|---|---|
| Start of one small program | about 20 ms | about 1 ms |
| 112 tests that use git a lot, two test processes | 35 to 64 s | 18 to 19 s |

`reins review open` started git 78 times in a test with three repos, so about 1.7 s went into starts alone. Nothing was measured on Windows or Linux.

Support does not get shorter: both versions are supported until 2028-11-14, .NET 10 as LTS and .NET 11 as STS [[2]](https://dotnet.microsoft.com/platform/support/policy/dotnet-core).

## Requirements

- **FR-001**: The release holds the move to .NET 11 and what the move needs, no new feature. Something that breaks can then be traced to the runtime.
- **FR-002**: The last version on .NET 10 is released before it and stays available to install.
- **FR-003**: Whoever has no .NET 11 learns it before or at the update, with the version they need and how to get it. `reins update` and the notes of the release say it.
- **FR-004**: Workspaces, runs, approvals, signatures and keys made by the version on .NET 10 are read by the new one without a step of the human.
- **FR-005**: The whole suite passes on .NET 11 on macOS, Windows and Linux. No test is dropped or loosened for the move.
- **FR-006**: The gain is measured again with the finished version, for `review open`, `step next` and the hooks, and noted here.

## Where .NET 10 is named

| Place | What |
|---|---|
| `src/Agentic.Tool/Agentic.Tool.fsproj`, `tests/Agentic.Tool.Tests/Agentic.Tool.Tests.fsproj` | `TargetFramework` |
| `.github/workflows/ci.yml` (two jobs), `.github/workflows/release.yml` | `dotnet-version` |
| `core/skills/azure-devops-cli/scripts/azure-devops-common.ps1`, `bench-toon.ps1` | a path with `net10.0` in it |
| `README.md`, `docs/reference/agent-checkpoints.md` | the requirement in words |

`.NET 10` in the examples of `reins recommend` is about the user's project and stays.

## Steps

1. Read the list of breaking changes from .NET 10 to 11 and note what touches `reins`: processes, files and links, JSON, signatures and SSH keys, the web server of the dashboard, F#.
2. Change the places above; build and test on three systems.
3. Try the update from the last version on .NET 10, with .NET 11 on the computer and without it.
4. Try with the owner: a review, a signature with Touch ID, the dashboard and the plugin for Claude Code.
5. Measure (FR-006), write the notes, release.

## Open questions

- **Q1** Only .NET 11, or one package for both? Proposed: only .NET 11. Both would mean testing each release twice, and the last version on .NET 10 stays available. How `dotnet tool install` picks one of two frameworks was not looked up.
- **Q2** The number of the version. Proposed: a new minor version, since the requirement for the user changes. It is chosen at the release.

## Not part of it

Fewer `git` calls in `review open`. That would help on every system and does not depend on .NET, so it may come before or after.
