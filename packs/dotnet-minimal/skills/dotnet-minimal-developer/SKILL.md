---
name: dotnet-minimal-developer
description: Load when the task touches *.csproj, *.sln or ASP.NET Core Minimal API code, for .NET stack rules, dotnet format, xUnit and dotgraph steps.
applies_to: [implement, review]
---

# Developer module — .NET Minimal API

Also honour `.agents/instructions/` (see core **Project instructions** /
`rules/project-instructions.mdc`) for repo-specific conventions beyond this pack.

## Stack rules

- ASP.NET Core **Minimal APIs**; one static class per route group; thin endpoints.
- Business logic in services behind interfaces, registered via DI.
- Prefer **records**, file-scoped namespaces, nullable reference types on.
- Follow `rules/dotnet-code-style.mdc`; build clean with warnings as errors.
- Memory: `Span`/`Memory`, pooled buffers where it matters; `unsafe` only with justification.
- CQRS where it adds clarity.

## Card of a repo

With a `Repo:` line in the brief the build, test and format commands of the brief replace the ones named here
(`build.command` too). For a script of this pack that the brief does not name, give the repo:
`-Folder <folder of the repo>`; without it the script stops, because it does not guess which repo is meant.

## After 7.4 — dotnet format (mandatory)

Immediately after **7.4 Write code**, run the **`dotnet-format`** skill:

```powershell
pwsh <dotnet-format skill folder>/scripts/dotnet-format.ps1
```

Then re-run `build.command` if format changed files, then continue to **7.5**.

## Optional Native AOT mode

- If the project enables Native AOT, also apply `rules/aot-safety.mdc`.
- Run `aot-compat-check` in step 7.7 and resolve `IL2xxx`/`IL3xxx` warnings.
- Keep serialization and dependency patterns trim-safe.

## Steps 7.5 / 7.6

- Unit tests: **xUnit**. At **7.5**, run the **`dotnet-unit-tests`** skill (mandatory):

```powershell
pwsh .agents/skills/dotnet-unit-tests/scripts/dotnet-unit-tests.ps1
```

Produces `TestResults/test-results.trx`, `TestResults/coverage/cobertura.xml`, and
`TestResults/azure-devops-results.json` for Azure DevOps `PublishTestResults@2` /
`PublishCodeCoverageResults@2`. Cite the JSON summary in handoff (coverage %), not raw XML.

- Integration: `WebApplicationFactory<Program>` for contract tests; external services via
  containers (e.g. `docker compose`). Use `-Filter` when integration tests are separate.

## 7.7 polish

Re-run `dotnet-format` with `-Verify` if needed; resolve remaining analyzer warnings.

## Internal NuGet package graphs (dotgraph)

When the solution has **multiple packable projects** with `<Version>` and
`<ProjectReference>` (internal NuGet suite), use **`dotnet-dotgraph`**:

```powershell
$DG = '<dotnet-dotgraph skill folder>/scripts/dotnet-dotgraph.ps1'

# First time only
pwsh $DG init

# After editing <Version> in .csproj
pwsh $DG diff
pwsh $DG sync -DryRun          # show proposals — human reviews
pwsh $DG sync -Interactive     # apply with per-package confirmation
```

Commit **`.dotgraph.json`** with version changes. See
[dotgraph on NuGet](https://www.nuget.org/packages/dotgraph).
