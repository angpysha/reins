# Implementation Plan: Basic Session UI

**Branch**: `ai-pipleine-refactor` | **Date**: 2026-07-20 | **Spec**: [spec.md](./spec.md)

## Summary

MVP local file-backed session browser over `_code_agent/`: list + detail
(checkpoints, Spec Kit link, agent handoff, lane). No tokens/hooks (006).
Single start command: `pwsh ./scripts/session-ui.ps1`.

UX polish (T007): light professional theme, list search/sort, sectioned detail with
breadcrumbs, refresh + auto-refresh, relative timestamps, soft-fail banners, responsive.

## Technical Context

**Stack**: PowerShell Core — scan disk, emit static HTML, serve via
`System.Net.HttpListener` on `127.0.0.1` (no cloud, no DB).

**Out of scope**: write actions, resume buttons, token meters, install wizard.

## Structure

```text
scripts/session-ui.ps1          # generate + serve
specs/007-basic-session-ui/     # spec + thin plan/tasks
```

## Constitution Check

- Spec-driven feature dir; human-review not required for read-only UI
- Secrets redacted in rendered JSON fields
- Tracker: `br` only
