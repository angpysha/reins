# Developer overlay — Node + TypeScript

Appended to the core `developer` agent when this pack is active.

## Stack rules

- `strict` TypeScript; explicit public return types; no implicit `any`.
- Small modules, pure functions; follow `rules/typescript-style.mdc`.

## Steps 7.5 / 7.6

- Unit tests with Vitest/Jest; integration tests at I/O boundaries (HTTP, DB, fs).

## 7.7 polish

`tsc --noEmit` clean; ESLint + Prettier applied; no warnings.
