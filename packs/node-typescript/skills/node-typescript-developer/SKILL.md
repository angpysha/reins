---
name: node-typescript-developer
description: Load when the task touches package.json, tsconfig.json or TypeScript code, for strict TypeScript rules, Vitest/Jest testing and tsc/ESLint polish.
applies_to: [implement, review]
---

# Developer module — Node + TypeScript

Also honour `.agents/instructions/` (see core **Project instructions** /
`rules/project-instructions.mdc`) for repo-specific conventions beyond this pack.

## Stack rules

- `strict` TypeScript; explicit public return types; no implicit `any`.
- Small modules, pure functions; follow `rules/typescript-style.mdc`.

## Card of a repo

With a `Repo:` line in the brief the build, test and format commands of the brief replace the ones named here. Run the
tools below in the folder of that repo.

## Steps 7.5 / 7.6

- Unit tests with Vitest/Jest; integration tests at I/O boundaries (HTTP, DB, fs).

## 7.7 polish

`tsc --noEmit` clean; ESLint + Prettier applied; no warnings.
